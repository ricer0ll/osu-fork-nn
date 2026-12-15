// osu-nn fork: Unix socket server publishing game state to the bot. Strictly one-way: the connection's
// incoming data is never read, so nothing the bot sends can affect the game.

using System;
using System.Collections.Concurrent;
using System.IO;
using System.Net.Sockets;
using System.Threading;
using osu.Framework.Logging;

namespace osu.Game.OsuNN
{
    public sealed class BotSideChannel : IDisposable
    {
        /// <summary>The running server, or null if it could not start.</summary>
        public static BotSideChannel? Current { get; private set; }

        private const int queue_capacity = 16384;

        public readonly string SocketPath;

        private readonly string lazerVersion;
        private readonly string forkVersion;
        private readonly Socket listener;
        private readonly Thread acceptThread;
        private readonly Thread writerThread;
        private readonly object clientLock = new object();

        private BlockingCollection<BotMessage> queue = new BlockingCollection<BotMessage>(queue_capacity);
        private Socket? client;
        private uint seq;
        private volatile bool connected;
        private volatile bool disposed;

        // Latest state messages, re-sent to a bot that connects later.
        private BotMessage? snapshotMapStart;
        private BotMessage? snapshotLayout;
        private BotMessage? snapshotState;

        /// <summary>Set by the gameplay reporter while a live play is in progress; cursor messages are only sent then.</summary>
        public volatile bool GameplayActive;

        /// <summary>True while a bot is connected; callers can skip building messages otherwise.</summary>
        public bool IsConnected => connected;

        public static void Start(string lazerVersion, string forkVersion)
        {
            if (Current != null)
                return;

            try
            {
                Current = new BotSideChannel(lazerVersion, forkVersion);
                Logger.Log($"[osu-nn] Bot side channel listening at {Current.SocketPath}");
            }
            catch (Exception e)
            {
                Logger.Error(e, "[osu-nn] Bot side channel could not start");
            }
        }

        public static void Stop()
        {
            Current?.Dispose();
            Current = null;
        }

        private BotSideChannel(string lazerVersion, string forkVersion)
        {
            this.lazerVersion = lazerVersion;
            this.forkVersion = forkVersion;

            string runtimeDir = Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR")
                                ?? throw new InvalidOperationException("XDG_RUNTIME_DIR is not set");
            string dir = Path.Combine(runtimeDir, "osu-nn");
            Directory.CreateDirectory(dir);
            File.SetUnixFileMode(dir, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

            SocketPath = Path.Combine(dir, "bot.sock");
            if (File.Exists(SocketPath))
                File.Delete(SocketPath); // stale socket from a previous run

            listener = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            listener.Bind(new UnixDomainSocketEndPoint(SocketPath));
            File.SetUnixFileMode(SocketPath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            listener.Listen(1);

            acceptThread = new Thread(acceptLoop) { IsBackground = true, Name = "osu-nn bot accept" };
            writerThread = new Thread(writeLoop) { IsBackground = true, Name = "osu-nn bot writer" };
            acceptThread.Start();
            writerThread.Start();
        }

        /// <summary>
        /// Queue a message. Never blocks; if the bot has stalled and the queue is full, the bot is disconnected.
        /// </summary>
        public void Send(BotMessage message)
        {
            switch (message.Type)
            {
                case BotMessageType.MapStart:
                    snapshotMapStart = message;
                    break;

                case BotMessageType.Layout:
                    snapshotLayout = message;
                    break;

                case BotMessageType.State:
                    snapshotState = message;
                    break;
            }

            if (!connected)
                return;

            if (!queue.TryAdd(message))
            {
                Logger.Log("[osu-nn] Bot fell behind (send queue full); disconnecting it");
                dropClient();
            }
        }

        /// <summary>Clears the map snapshot (gameplay ended), so a later bot doesn't get a stale map.</summary>
        public void ClearMap()
        {
            snapshotMapStart = null;
            snapshotLayout = null;
        }

        public void SendCursor(double beatmapTime, float x, float y, byte keys)
        {
            if (!connected || !GameplayActive)
                return;

            Send(new BotPayloadWriter()
                 .I64(BotProtocol.MonotonicNs()).F64(beatmapTime).F32(x).F32(y).U8(keys)
                 .Build(BotMessageType.Cursor));
        }

        private BotMessage hello() => new BotPayloadWriter()
                                      .U16(BotProtocol.PROTOCOL_VERSION)
                                      .I32(Environment.ProcessId)
                                      .Str(lazerVersion)
                                      .Str(forkVersion)
                                      .Build(BotMessageType.Hello);

        private void acceptLoop()
        {
            try
            {
                acceptLoopInner();
            }
            catch (Exception e)
            {
                Logger.Error(e, "[osu-nn] Bot side channel accept loop stopped");
            }
        }

        private void acceptLoopInner()
        {
            while (!disposed)
            {
                Socket socket;

                try
                {
                    socket = listener.Accept();
                }
                catch (Exception) when (disposed)
                {
                    return;
                }
                catch (Exception e)
                {
                    Logger.Error(e, "[osu-nn] Bot side channel accept failed");
                    Thread.Sleep(500);
                    continue;
                }

                // Nothing here may throw out of this thread: an unhandled exception would crash the game.
                try
                {
                    // The bot's incoming data is never read; shut down receiving entirely.
                    socket.Shutdown(SocketShutdown.Receive);

                    lock (clientLock)
                    {
                        closeClientLocked();
                        queue = new BlockingCollection<BotMessage>(queue_capacity);
                        seq = 0;
                        client = socket;

                        queue.TryAdd(hello());
                        if (snapshotMapStart != null) queue.TryAdd(snapshotMapStart);
                        if (snapshotLayout != null) queue.TryAdd(snapshotLayout);
                        if (snapshotState != null) queue.TryAdd(snapshotState);
                        connected = true;
                    }

                    Logger.Log("[osu-nn] Bot connected");
                }
                catch (Exception e)
                {
                    Logger.Error(e, "[osu-nn] Bot side channel could not set up a connection");
                    socket.Dispose();
                }
            }
        }

        private void writeLoop()
        {
            try
            {
                writeLoopInner();
            }
            catch (Exception e)
            {
                // Never let a side channel error escape a background thread (it would crash the game).
                Logger.Error(e, "[osu-nn] Bot side channel writer stopped");
                dropClient();
            }
        }

        private void writeLoopInner()
        {
            byte[] header = new byte[BotProtocol.HEADER_SIZE];

            while (!disposed)
            {
                BlockingCollection<BotMessage> q = queue;
                BotMessage message;

                try
                {
                    if (!q.TryTake(out message!, 100))
                        continue;
                }
                catch (Exception)
                {
                    continue; // queue replaced or disposed
                }

                Socket? target;
                uint n;

                lock (clientLock)
                {
                    if (q != queue || client == null)
                        continue; // message for a previous connection

                    target = client;
                    n = seq++;
                }

                try
                {
                    BotProtocol.WriteHeader(header, message, n);
                    target.Send(header);
                    if (message.Payload.Length > 0)
                        target.Send(message.Payload);
                }
                catch (Exception)
                {
                    Logger.Log("[osu-nn] Bot disconnected");
                    dropClient();
                }
            }
        }

        private void dropClient()
        {
            lock (clientLock)
                closeClientLocked();
        }

        private void closeClientLocked()
        {
            connected = false;

            if (client == null)
                return;

            try
            {
                client.Close();
            }
            catch (Exception)
            {
                // already gone
            }

            client = null;
        }

        public void Dispose()
        {
            if (disposed)
                return;

            disposed = true;
            dropClient();

            try
            {
                listener.Close();
            }
            catch (Exception)
            {
                // ignore
            }

            try
            {
                if (File.Exists(SocketPath))
                    File.Delete(SocketPath);
            }
            catch (Exception)
            {
                // ignore
            }
        }
    }
}
