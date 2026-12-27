namespace AutoHotKeyTrigger
{
    using System.Collections.Generic;
    using System.Diagnostics;
    using ClickableTransparentOverlay.Win32;

    /// <summary>
    ///     Remembers when keys used by rule conditions were last down.
    /// </summary>
    internal static class KeyHistory
    {
        private static readonly Stopwatch Clock = Stopwatch.StartNew();

        // key -> time (seconds) it was last seen down, null if not seen yet.
        private static readonly Dictionary<VK, double?> LastDown = new();
        private static readonly List<VK> Tracked = new();

        /// <summary>
        ///     Samples all tracked keys. Called every frame so a tap isn't missed while a rule
        ///     is cooling down or an earlier condition of it is false.
        /// </summary>
        public static void Poll()
        {
            foreach (var vk in Tracked)
            {
                if (Utils.IsKeyPressed(vk))
                {
                    LastDown[vk] = Clock.Elapsed.TotalSeconds;
                }
            }
        }

        /// <summary>
        ///     True while the key is down and for <paramref name="seconds" /> after it was last down.
        /// </summary>
        public static bool WasPressedWithin(VK vk, double seconds)
        {
            if (!LastDown.ContainsKey(vk))
            {
                LastDown[vk] = null;
                Tracked.Add(vk);
            }

            if (Utils.IsKeyPressed(vk))
            {
                LastDown[vk] = Clock.Elapsed.TotalSeconds;
            }

            var last = LastDown[vk];
            return last.HasValue && Clock.Elapsed.TotalSeconds - last.Value <= seconds;
        }
    }
}
