// <copyright file="MapDriftRecorder.cs" company="None">
// Copyright (c) None. All rights reserved.
// </copyright>

namespace Radar
{
    using System;
    using System.Collections.Generic;
    using System.Linq;
    using System.Numerics;
    using System.Text;
    using GameHelper;
    using GameHelper.RemoteObjects.Components;
    using GameHelper.RemoteObjects.UiElement;

    /// <summary>
    /// Debug helper for large-map drift: records the map values for a few seconds and compares
    /// frames where the player stands still with frames where the player moves.
    /// </summary>
    internal sealed class MapDriftRecorder
    {
        private const int StartDelayMs = 3000;
        private const int DurationMs = 12000;
        private const int ElementBytes = 0x600;

        private readonly Dictionary<string, Range[]> metrics = new();
        private readonly Range[][] floats = new Range[ElementBytes / 4][];
        private readonly byte[] buffer = new byte[ElementBytes];
        private long startAt;
        private long endAt;
        private long lastMoveAt;
        private Vector2 lastGrid;
        private IntPtr lastAddress;
        private int addressChanges;
        private int standingFrames;
        private int movingFrames;
        private int coopFrames;
        private int otherPlayerFrames;
        private int hiddenFrames;

        internal bool IsRunning { get; private set; }

        internal string Status
        {
            get
            {
                var now = Environment.TickCount64;
                return now < this.startAt
                    ? $"starts in {(this.startAt - now + 999) / 1000} s, go back to the game"
                    : $"recording, {Math.Max(0, (this.endAt - now + 999) / 1000)} s left: stand, then walk";
            }
        }

        internal void Start()
        {
            this.metrics.Clear();
            Array.Clear(this.floats);
            this.startAt = Environment.TickCount64 + StartDelayMs;
            this.endAt = this.startAt + DurationMs;
            this.lastMoveAt = 0;
            this.lastGrid = Vector2.Zero;
            this.lastAddress = IntPtr.Zero;
            this.addressChanges = this.standingFrames = this.movingFrames = 0;
            this.coopFrames = this.otherPlayerFrames = this.hiddenFrames = 0;
            this.IsRunning = true;
        }

        /// <summary>Adds one frame. Returns the report once the recording is over, otherwise null.</summary>
        internal string? Sample(LargeMapUiElement map, Render player, Vector2 trackingPos, bool coopActive, bool hasOtherPlayer)
        {
            var now = Environment.TickCount64;
            if (!this.IsRunning || now < this.startAt)
            {
                return null;
            }

            if (now >= this.endAt)
            {
                this.IsRunning = false;
                return this.Report();
            }

            if (!map.IsVisible)
            {
                this.hiddenFrames++;
                return null;
            }

            var grid = new Vector2(player.GridPosition.X, player.GridPosition.Y);
            if (this.lastGrid != Vector2.Zero && Vector2.Distance(grid, this.lastGrid) > 0.05f)
            {
                this.lastMoveAt = now;
            }

            this.lastGrid = grid;
            var group = now - this.lastMoveAt < 150 ? 1 : 0;
            if (group == 1)
            {
                this.movingFrames++;
            }
            else
            {
                this.standingFrames++;
            }

            this.coopFrames += coopActive ? 1 : 0;
            this.otherPlayerFrames += hasOtherPlayer ? 1 : 0;
            if (this.lastAddress != IntPtr.Zero && this.lastAddress != map.Address)
            {
                this.addressChanges++;
            }

            this.lastAddress = map.Address;

            var window = Core.Process.WindowArea;
            var onScreen = Core.States.InGameStateObject.CurrentWorldInstance
                .WorldToScreen(player.WorldPosition, player.TerrainHeight);
            this.Add("player screen X - window center", group, onScreen.X - (window.Width / 2f));
            this.Add("player screen Y - window center", group, onScreen.Y - (window.Height / 2f));
            this.Add("map center X", group, map.Center.X);
            this.Add("map center Y", group, map.Center.Y);
            this.Add("shift X", group, map.Shift.X);
            this.Add("shift Y", group, map.Shift.Y);
            this.Add("default shift X", group, map.DefaultShift.X);
            this.Add("default shift Y", group, map.DefaultShift.Y);
            this.Add("zoom", group, map.Zoom);
            this.Add("tracked pos - player pos (grid)", group, Vector2.Distance(trackingPos, grid));

            if (UiRootScanner.TryReadElement(map.Address, this.buffer))
            {
                for (var i = 0; i < this.floats.Length; i++)
                {
                    var value = BitConverter.ToSingle(this.buffer, i * 4);
                    if (value == 0f || (float.IsFinite(value) && Math.Abs(value) is > 0.001f and < 100000f))
                    {
                        this.floats[i] ??= new Range[2];
                        this.floats[i][group].Add(value);
                    }
                }
            }

            return null;
        }

        private void Add(string name, int group, float value)
        {
            if (!this.metrics.TryGetValue(name, out var ranges))
            {
                this.metrics[name] = ranges = new Range[2];
            }

            ranges[group].Add(value);
        }

        private string Report()
        {
            var sb = new StringBuilder();
            var window = Core.Process.WindowArea;
            sb.AppendLine($"map drift, controller={Core.GHSettings.EnableControllerMode} window={window.Width}x{window.Height}");
            sb.AppendLine($"frames standing={this.standingFrames} moving={this.movingFrames} mapHidden={this.hiddenFrames}");
            sb.AppendLine($"coopActive={this.coopFrames} otherPlayer={this.otherPlayerFrames} mapAddressChanges={this.addressChanges}");
            sb.AppendLine("name: standing avg [min..max] | moving avg [min..max]");
            foreach (var (name, ranges) in this.metrics)
            {
                sb.AppendLine($"{name}: {ranges[0]} | {ranges[1]}");
            }

            sb.AppendLine("map element floats that changed:");
            var changed = this.floats
                .Select((ranges, i) => (ranges, offset: i * 4))
                .Where(f => f.ranges != null && Range.Spread(f.ranges[0], f.ranges[1]) > 0.01f)
                .Take(60);
            foreach (var (ranges, offset) in changed)
            {
                sb.AppendLine($"+0x{offset:X}: {ranges[0]} | {ranges[1]}");
            }

            return sb.ToString();
        }

        private struct Range
        {
            private int count;
            private double sum;
            private float min;
            private float max;

            internal static float Spread(Range a, Range b)
            {
                if (a.count == 0)
                {
                    return b.max - b.min;
                }

                if (b.count == 0)
                {
                    return a.max - a.min;
                }

                return Math.Max(a.max, b.max) - Math.Min(a.min, b.min);
            }

            internal void Add(float value)
            {
                this.min = this.count == 0 ? value : Math.Min(this.min, value);
                this.max = this.count == 0 ? value : Math.Max(this.max, value);
                this.sum += value;
                this.count++;
            }

            public override readonly string ToString() => this.count == 0
                ? "-"
                : FormattableString.Invariant($"{this.sum / this.count:0.##} [{this.min:0.##}..{this.max:0.##}]");
        }
    }
}
