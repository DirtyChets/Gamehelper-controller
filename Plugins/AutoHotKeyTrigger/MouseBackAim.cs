// <copyright file="MouseBackAim.cs" company="PlaceholderCompany">
// Copyright (c) PlaceholderCompany. All rights reserved.
// </copyright>

namespace AutoHotKeyTrigger
{
    using System;
    using System.Numerics;
    using System.Runtime.InteropServices;
    using System.Threading.Tasks;
    using ClickableTransparentOverlay.Win32;
    using GameHelper;
    using GameHelper.RemoteObjects.Components;
    using GameHelper.Utils;

    /// <summary>
    ///     Keyboard and mouse version of the reversed aim: moves the cursor behind the character,
    ///     presses the key and puts the cursor back. A skill that jumps away from the cursor then
    ///     carries the character forward.
    /// </summary>
    public static class MouseBackAim
    {
        private static volatile bool busy;

        /// <summary>Is the key physically down right now.</summary>
        /// <param name="key">key to check.</param>
        /// <returns>true if down.</returns>
        public static bool IsKeyDown(VK key)
        {
            return (GetAsyncKeyState((int)key) & 0x8000) != 0;
        }

        /// <summary>Starts the reversed aim and key press.</summary>
        /// <param name="key">skill key.</param>
        /// <param name="holdMs">how long the cursor stays behind the character after the press.</param>
        /// <returns>true if started.</returns>
        public static bool Dash(VK key, int holdMs)
        {
            if (busy || Core.GHSettings.EnableControllerMode || !GetCursorPos(out var cursor))
            {
                return false;
            }

            var inGame = Core.States.InGameStateObject;
            if (!inGame.CurrentAreaInstance.Player.TryGetComponent<Render>(out var render))
            {
                return false;
            }

            var area = Core.Process.WindowArea;
            var onScreen = inGame.CurrentWorldInstance.WorldToScreen(render.WorldPosition, render.TerrainHeight);
            var player = new Vector2(area.X + onScreen.X, area.Y + onScreen.Y);

            // WASD movement gives the direction. Without it (click to move) the character goes
            // toward the cursor, so the cursor is mirrored through the character.
            var move = Vector2.Zero;
            move.X += IsKeyDown((VK)'D') ? 1 : 0;
            move.X -= IsKeyDown((VK)'A') ? 1 : 0;
            move.Y += IsKeyDown((VK)'S') ? 1 : 0;
            move.Y -= IsKeyDown((VK)'W') ? 1 : 0;

            var target = move == Vector2.Zero
                ? (player * 2) - new Vector2(cursor.X, cursor.Y)
                : player - (Vector2.Normalize(move) * (area.Height * 0.3f));
            var x = (int)Math.Clamp(target.X, area.X + 5, area.X + area.Width - 5);
            var y = (int)Math.Clamp(target.Y, area.Y + 5, area.Y + area.Height - 5);

            busy = true;
            _ = Task.Run(async () =>
            {
                try
                {
                    SetCursorPos(x, y);
                    await Task.Delay(40);
                    MiscHelper.KeyUp(key);
                    await Task.Delay(holdMs);
                    SetCursorPos(cursor.X, cursor.Y);
                }
                finally
                {
                    busy = false;
                }
            });
            return true;
        }

        [DllImport("user32.dll")]
        private static extern short GetAsyncKeyState(int virtualKey);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetCursorPos(out Point point);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool SetCursorPos(int x, int y);

        [StructLayout(LayoutKind.Sequential)]
        private struct Point
        {
            public int X;
            public int Y;
        }
    }
}
