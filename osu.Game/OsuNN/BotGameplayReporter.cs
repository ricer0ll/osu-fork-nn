// osu-nn fork: reports one gameplay session (map, clock, judgements, state, layout) to the bot side channel.
// Read-only: it observes gameplay and never changes it.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Newtonsoft.Json;
using osu.Framework.Allocation;
using osu.Framework.Bindables;
using osu.Framework.Configuration;
using osu.Framework.Graphics;
using osu.Framework.Input.Handlers.Mouse;
using osu.Framework.Logging;
using osu.Framework.Platform;
using osu.Game.Beatmaps;
using osu.Game.Extensions;
using osu.Game.Online.API;
using osu.Game.Rulesets.Judgements;
using osu.Game.Rulesets.Mods;
using osu.Game.Rulesets.Objects;
using osu.Game.Rulesets.Scoring;
using osu.Game.Rulesets.UI;
using osu.Game.Screens.Play;
using osuTK;

namespace osu.Game.OsuNN
{
    public partial class BotGameplayReporter : Component
    {
        private readonly DrawableRuleset drawableRuleset;
        private readonly GameplayClockContainer clockContainer;
        private readonly ScoreProcessor scoreProcessor;
        private readonly GameplayState gameplayState;
        private readonly WorkingBeatmap workingBeatmap;

        private readonly Dictionary<HitObject, int> topLevelIndex = new Dictionary<HitObject, int>(ReferenceEqualityComparer.Instance);

        private BotGameState state = BotGameState.Idle;
        private bool finished;
        private (Vector4 playfield, int w, int h, WindowMode mode, string display, System.Drawing.Rectangle bounds)? lastLayout;
        private (Vector4 playfield, int w, int h, WindowMode mode, string display, System.Drawing.Rectangle bounds)? pendingLayout;
        private double pendingSince;

        // The playfield animates (e.g. Player's 750 ms scale-in). Send when it moved >= 0.5 px since the last
        // layout sent, or once it has been steady for 100 ms (so the final rectangle is always sent exactly).
        private const float layout_threshold_px = 0.5f;
        private const double layout_settle_ms = 100;

        [Resolved]
        private GameHost host { get; set; } = null!;

        [Resolved]
        private Storage storage { get; set; } = null!;

        private static BotSideChannel? channel => BotSideChannel.Current;

        public BotGameplayReporter(DrawableRuleset drawableRuleset, GameplayClockContainer clockContainer, ScoreProcessor scoreProcessor,
                                   GameplayState gameplayState, WorkingBeatmap workingBeatmap)
        {
            this.drawableRuleset = drawableRuleset;
            this.clockContainer = clockContainer;
            this.scoreProcessor = scoreProcessor;
            this.gameplayState = gameplayState;
            this.workingBeatmap = workingBeatmap;
        }

        private bool broken;
        private IBindable<bool> windowActive = null!;

        /// <summary>Runs reporting code; an error disables the reporter instead of affecting gameplay.</summary>
        private void safe(Action action)
        {
            if (broken)
                return;

            try
            {
                action();
            }
            catch (Exception e)
            {
                broken = true;
                Logger.Error(e, "[osu-nn] Bot gameplay reporter failed; reporting disabled for this play");
            }
        }

        protected override void LoadComplete()
        {
            base.LoadComplete();
            safe(start);
        }

        private void start()
        {
            if (channel == null)
                return;

            var objects = gameplayState.Beatmap.HitObjects;
            for (int i = 0; i < objects.Count; i++)
                indexNested(objects[i], i);

            sendMapStart();
            sendLayoutIfChanged();
            setState(BotGameState.Loading);
            channel.GameplayActive = true;

            // Diagnostics: lazer pauses gameplay when the window loses focus (if enabled); log focus changes.
            windowActive = host.IsActive.GetBoundCopy();
            windowActive.BindValueChanged(a => Logger.Log($"[osu-nn] Game window {(a.NewValue ? "gained" : "lost")} focus "
                                                          + $"at {drawableRuleset.FrameStableClock.CurrentTime:0} ms"));
            clockContainer.IsPaused.BindValueChanged(p => Logger.Log($"[osu-nn] Gameplay {(p.NewValue ? "paused" : "resumed")} "
                                                                     + $"at {drawableRuleset.FrameStableClock.CurrentTime:0} ms"));

            drawableRuleset.NewResult += onNewResult;
            clockContainer.OnSeek += onSeek;
            clockContainer.IsPaused.BindValueChanged(_ => safe(updatePlayState));
            scoreProcessor.HasCompleted.BindValueChanged(c => safe(() =>
            {
                if (c.NewValue && !gameplayState.HasFailed)
                    finish(BotGameState.Completed);
            }));
        }

        private void indexNested(HitObject h, int index)
        {
            topLevelIndex[h] = index;
            foreach (var nested in h.NestedHitObjects)
                indexNested(nested, index);
        }

        protected override void Update()
        {
            base.Update();
            safe(report);
        }

        private void report()
        {
            if (channel == null || finished)
                return;

            if (gameplayState.HasFailed)
            {
                finish(BotGameState.Failed);
                return;
            }

            updatePlayState();
            sendLayoutIfChanged();

            if (!channel.IsConnected)
                return;

            var clock = drawableRuleset.FrameStableClock;
            bool paused = clockContainer.IsPaused.Value;
            // The frame-stable clock keeps IsRunning set while gameplay is paused; report it as stopped.
            bool running = clock.IsRunning && !paused;
            byte flags = 0;
            if (running) flags |= 1;
            if (paused) flags |= 2;
            if (clock.IsCatchingUp.Value) flags |= 4;

            channel.Send(new BotPayloadWriter()
                         .I64(BotProtocol.MonotonicNs())
                         .F64(clock.CurrentTime)
                         .F64(running ? clock.Rate : 0)
                         .U8(flags)
                         // appended in v1: the smooth gameplay clock the frame-stable clock follows (it can lag
                         // behind on late frames, then catch up)
                         .F64(clockContainer.CurrentTime)
                         .Build(BotMessageType.Clock));
        }

        private void updatePlayState()
        {
            if (finished)
                return;

            // The clock also stops when the fail animation ends: that's a fail, not a pause.
            if (gameplayState.HasFailed)
            {
                finish(BotGameState.Failed);
                return;
            }

            if (clockContainer.IsPaused.Value)
            {
                if (state == BotGameState.Playing)
                    setState(BotGameState.Paused);
            }
            else if (drawableRuleset.FrameStableClock.IsRunning && state != BotGameState.Playing)
                setState(BotGameState.Playing);
        }

        private void setState(BotGameState newState, double? time = null)
        {
            state = newState;
            channel?.Send(new BotPayloadWriter()
                          .I64(BotProtocol.MonotonicNs())
                          .U8((byte)newState)
                          .F64(time ?? drawableRuleset.FrameStableClock.CurrentTime)
                          .Build(BotMessageType.State));
        }

        private void finish(BotGameState endState)
        {
            if (finished)
                return;

            setState(endState);
            finished = true;

            if (channel != null)
            {
                channel.GameplayActive = false;
                channel.ClearMap();
            }
        }

        /// <summary>Player is restarting the map.</summary>
        public void ReportRestart() => safe(() => finish(BotGameState.Restart));

        /// <summary>Player is exiting gameplay.</summary>
        public void ReportExit() => safe(() => finish(BotGameState.Exited));

        private void onSeek() => safe(() =>
        {
            if (!finished)
                setState(BotGameState.Seek, clockContainer.CurrentTime);
        });

        private void sendMapStart()
        {
            var beatmapInfo = workingBeatmap.BeatmapInfo;
            string osuPath = string.Empty;

            var file = beatmapInfo.File;
            if (file != null)
                osuPath = storage.GetFullPath(Path.Combine("files", file.File.GetStoragePath()));

            IReadOnlyList<Mod> mods = gameplayState.Mods;
            double rate = 1;
            foreach (var mod in mods.OfType<IApplicableToRate>())
                rate = mod.ApplyToRate(0, rate);

            byte[] md5 = new byte[16];
            if (!string.IsNullOrEmpty(beatmapInfo.MD5Hash))
                md5 = Convert.FromHexString(beatmapInfo.MD5Hash);

            channel?.Send(new BotPayloadWriter()
                          .I32(beatmapInfo.OnlineID)
                          .Bytes(md5)
                          .Str(osuPath)
                          .U8((byte)gameplayState.Ruleset.RulesetInfo.OnlineID)
                          .F64(rate)
                          .Str(JsonConvert.SerializeObject(mods.Select(m => new APIMod(m))))
                          .F64(drawableRuleset.GameplayStartTime)
                          .Build(BotMessageType.MapStart));
        }

        private void sendLayoutIfChanged()
        {
            var window = host.Window;
            if (window == null)
                return;

            var toScreen = drawableRuleset.Playfield.GamefieldToScreenSpace;
            Vector2 topLeft = toScreen(Vector2.Zero);
            Vector2 bottomRight = toScreen(new Vector2(512, 384));
            var playfield = new Vector4(topLeft.X, topLeft.Y, bottomRight.X - topLeft.X, bottomRight.Y - topLeft.Y);
            var display = window.CurrentDisplayBindable.Value;
            var layout = (playfield, window.ClientSize.Width, window.ClientSize.Height, window.WindowMode.Value,
                          display?.Name ?? string.Empty, display?.Bounds ?? default);

            if (lastLayout != null && lastLayout.Value.Equals(layout))
            {
                pendingLayout = null;
                return;
            }

            if (pendingLayout == null || !pendingLayout.Value.Equals(layout))
            {
                pendingLayout = layout;
                pendingSince = Time.Current;
            }

            bool bigMove = lastLayout == null
                           || !lastLayout.Value.Item2.Equals(layout.Item2) || !lastLayout.Value.Item3.Equals(layout.Item3)
                           || lastLayout.Value.Item4 != layout.Item4 || lastLayout.Value.Item5 != layout.Item5
                           || !lastLayout.Value.Item6.Equals(layout.Item6)
                           || maxDiff(lastLayout.Value.playfield, playfield) >= layout_threshold_px;
            bool settled = Time.Current - pendingSince >= layout_settle_ms;

            if (!bigMove && !settled)
                return;

            lastLayout = layout;
            pendingLayout = null;

            byte mode = layout.Item4 switch
            {
                WindowMode.Borderless => 1,
                WindowMode.Fullscreen => 2,
                _ => 0,
            };

            channel?.Send(new BotPayloadWriter()
                          .F32(playfield.X).F32(playfield.Y).F32(playfield.Z).F32(playfield.W)
                          .I32(layout.Item2).I32(layout.Item3)
                          .U8(mode)
                          .Str(layout.Item5)
                          .I32(layout.Item6.X).I32(layout.Item6.Y).I32(layout.Item6.Width).I32(layout.Item6.Height)
                          // appended in v1: relative ("high precision") mouse mode ignores absolute devices
                          .U8((byte)(mouseRelativeMode() ? 1 : 0))
                          .Build(BotMessageType.Layout));
        }

        private bool mouseRelativeMode() =>
            host.AvailableInputHandlers.OfType<MouseHandler>().Any(h => h.Enabled.Value && h.UseRelativeMode.Value);

        private static float maxDiff(Vector4 a, Vector4 b) =>
            Math.Max(Math.Max(Math.Abs(a.X - b.X), Math.Abs(a.Y - b.Y)), Math.Max(Math.Abs(a.Z - b.Z), Math.Abs(a.W - b.W)));

        private void onNewResult(JudgementResult r) => safe(() => sendResult(r));

        private void sendResult(JudgementResult r)
        {
            if (channel?.IsConnected != true || finished)
                return;

            channel.Send(new BotPayloadWriter()
                         .I64(BotProtocol.MonotonicNs())
                         .I32(topLevelIndex.TryGetValue(r.HitObject, out int index) ? index : -1)
                         .U8(kindOf(r.HitObject))
                         .U8(resultCode(r.Type))
                         .F64(r.TimeOffset)
                         .I32(r.ComboAfterJudgement)
                         .Build(BotMessageType.Judgement));
        }

        // osu.Game does not reference the osu! ruleset assembly, so object kinds are identified by type name.
        private static byte kindOf(HitObject h) => h.GetType().Name switch
        {
            "HitCircle" => 0,
            "SliderHeadCircle" => 1,
            "SliderTick" => 2,
            "SliderRepeat" => 3,
            "SliderTailCircle" => 4,
            "Spinner" => 5,
            "SpinnerTick" or "SpinnerBonusTick" => 6,
            "Slider" => 7,
            _ => 255,
        };

        // Protocol result codes, stable across lazer versions (HitResult's numeric values are not guaranteed).
        private static byte resultCode(HitResult r) => r switch
        {
            HitResult.None => 0,
            HitResult.Miss => 1,
            HitResult.Meh => 2,
            HitResult.Ok or HitResult.Good => 3,
            HitResult.Great or HitResult.Perfect => 4,
            HitResult.SmallTickHit or HitResult.LargeTickHit => 5,
            HitResult.SmallTickMiss or HitResult.LargeTickMiss => 6,
            HitResult.SliderTailHit => 7,
            HitResult.IgnoreHit => 8,
            HitResult.IgnoreMiss => 9,
            HitResult.SmallBonus or HitResult.LargeBonus => 10,
            HitResult.ComboBreak => 11,
            _ => 255,
        };

        protected override void Dispose(bool isDisposing)
        {
            safe(() =>
            {
                if (!finished)
                    finish(BotGameState.Exited);
            });

            drawableRuleset.NewResult -= onNewResult;
            clockContainer.OnSeek -= onSeek;
            base.Dispose(isDisposing);
        }
    }
}
