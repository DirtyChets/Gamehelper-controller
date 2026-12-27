// <copyright file="ControllerPanelDetector.cs" company="PlaceholderCompany">
// Copyright (c) PlaceholderCompany. All rights reserved.
// </copyright>

namespace AutoHotKeyTrigger
{
    using System;
    using System.Collections.Generic;
    using System.Diagnostics;
    using System.Globalization;
    using System.IO;
    using System.Runtime.InteropServices;
    using System.Text;
    using GameHelper;

    /// <summary>
    ///     Recognises open panels by what they look like instead of where they sit in memory.
    ///     The fixed panel offsets only cover the keyboard UI, so in controller mode the user
    ///     teaches the panels once: while learning, every big UI element that appears on top of
    ///     the normal HUD is remembered by its size and the sizes of its children.
    /// </summary>
    public sealed class ControllerPanelDetector
    {
        private const int ChildrenOffset = 0x10;
        private const int SelfOffset = 0x08;
        private const int FlagsOffset = 0x168;
        private const int PositionOffset = 0x100;
        private const int StringIdOffset = 0x128;
        private const int SizeOffset = 0x270;
        private const int ReadSize = 0x278;
        private const uint VisibleMask = 0x800;
        private const int MaxDepth = 3;
        private const float MinSide = 300f;
        private const int CountdownSeconds = 5;

        private readonly Stopwatch sinceScan = Stopwatch.StartNew();
        private readonly Stopwatch learningTime = new();
        private readonly HashSet<string> baseline = new();
        private readonly byte[] buffer = new byte[ReadSize];
        private readonly HashSet<string> recorded = new();
        private bool baselineTaken;
        private bool open;
        private string logPath = string.Empty;

        /// <summary>Gets a value indicating whether learning is running.</summary>
        public bool IsLearning => this.learningTime.IsRunning;

        /// <summary>Gets the text to show about the learning progress.</summary>
        public string LearningStatus => !this.IsLearning ? string.Empty
            : !this.baselineTaken
                ? $"Keep every panel closed, use only the gamepad... {Math.Max(0, CountdownSeconds - (int)this.learningTime.Elapsed.TotalSeconds)}"
                : "Now open and close each panel with the gamepad. Untick when done.";

        /// <summary>Starts learning.</summary>
        /// <param name="detailsPath">text file that gets one line about every new element.</param>
        public void StartLearning(string detailsPath)
        {
            this.logPath = detailsPath;
            this.recorded.Clear();
            this.WriteDetails($"=== learning started {DateTime.Now:yyyy-MM-dd HH:mm:ss}");
            this.baseline.Clear();
            this.baselineTaken = false;
            this.learningTime.Restart();
        }

        /// <summary>Stops learning.</summary>
        public void StopLearning()
        {
            this.learningTime.Reset();
        }

        /// <summary>
        ///     Call every frame while in game. Scans ten times a second.
        /// </summary>
        /// <param name="learned">panel signatures; learning adds to this list.</param>
        /// <returns>true while a learned panel is visible.</returns>
        public bool Update(List<string> learned)
        {
            if (this.sinceScan.ElapsedMilliseconds < 100)
            {
                return this.open;
            }

            this.sinceScan.Restart();
            this.open = false;
            var takingBaseline = this.IsLearning && !this.baselineTaken;
            if (takingBaseline && this.learningTime.Elapsed.TotalSeconds < CountdownSeconds)
            {
                return false;
            }

            if (!this.IsLearning && learned.Count == 0)
            {
                return false;
            }

            var root = Core.States.InGameStateObject.GameUi.Address;
            var pid = (int)Core.Process.Pid;
            if (root == IntPtr.Zero || pid == 0)
            {
                return false;
            }

            var process = OpenProcess(0x0010 | 0x0400, false, pid);
            if (process == IntPtr.Zero)
            {
                return false;
            }

            try
            {
                this.Walk(process, root, 0, takingBaseline, learned, string.Empty, false);
            }
            finally
            {
                CloseHandle(process);
            }

            if (takingBaseline)
            {
                this.baselineTaken = true;
            }

            return this.open;
        }

        private void Walk(IntPtr process, IntPtr parent, int depth, bool takingBaseline, List<string> learned, string parentPath, bool insideNew)
        {
            var children = this.Children(process, parent);
            for (var index = 0; index < children.Count; index++)
            {
                var child = children[index];
                if (!this.TryReadVisible(process, child, out var width, out var height))
                {
                    continue;
                }

                var path = parentPath.Length == 0 ? $"{index}" : $"{parentPath}/{index}";
                var childInsideNew = insideNew;

                if (width >= MinSide && height >= MinSide && width < 10000 && height < 10000)
                {
                    var signature = this.Signature(process, child, width, height);
                    if (takingBaseline)
                    {
                        this.baseline.Add(signature);
                    }
                    else if (this.IsLearning && !this.baseline.Contains(signature))
                    {
                        // only the outermost new element is saved for matching, but the ones
                        // inside it are still written to the details file.
                        if (!insideNew && !learned.Contains(signature))
                        {
                            learned.Add(signature);
                        }

                        if (this.recorded.Add($"{path}|{signature}"))
                        {
                            this.WriteDetails(this.Describe(process, child, path, !insideNew));
                        }

                        this.open = true;
                        childInsideNew = true;
                    }
                    else if (learned.Contains(signature))
                    {
                        this.open = true;
                        continue;
                    }
                }

                if (depth + 1 < MaxDepth)
                {
                    this.Walk(process, child, depth + 1, takingBaseline, learned, path, childInsideNew);
                }
            }
        }

        // One line: where the element sits, its name (if the game gave it one) and its visible children.
        private string Describe(IntPtr process, IntPtr element, string path, bool outermost)
        {
            var children = this.Children(process, element);
            var kids = new StringBuilder();
            var visible = 0;
            for (var i = 0; i < children.Count; i++)
            {
                if (!this.TryReadVisible(process, children[i], out var w, out var h))
                {
                    continue;
                }

                if (visible++ < 12)
                {
                    var kidId = this.StringId(process);
                    kids.Append(CultureInfo.InvariantCulture, $" [{i}:{w:0}x{h:0} \"{kidId}\"]");
                }
            }

            if (!this.TryReadVisible(process, element, out var width, out var height))
            {
                return $"path={path} (closed before it could be read)";
            }

            var x = BitConverter.ToSingle(this.buffer, PositionOffset);
            var y = BitConverter.ToSingle(this.buffer, PositionOffset + 4);
            var id = this.StringId(process);
            return string.Create(
                CultureInfo.InvariantCulture,
                $"t={this.learningTime.Elapsed.TotalSeconds:0.0} path={path} outer={(outermost ? 1 : 0)} id=\"{id}\" " +
                $"size={width:0}x{height:0} pos={x:0},{y:0} children={children.Count} visible={visible}{kids}");
        }

        // std::wstring of the element currently in the buffer; short strings are stored inline.
        private string StringId(IntPtr process)
        {
            var length = BitConverter.ToInt32(this.buffer, StringIdOffset + 0x10);
            var capacity = BitConverter.ToInt32(this.buffer, StringIdOffset + 0x18);
            if (length <= 0 || length > 128 || capacity < length)
            {
                return string.Empty;
            }

            if (capacity < 8)
            {
                return Encoding.Unicode.GetString(this.buffer, StringIdOffset, length * 2);
            }

            var chars = new byte[length * 2];
            var pointer = (IntPtr)BitConverter.ToInt64(this.buffer, StringIdOffset);
            return ReadProcessMemory(process, pointer, chars, (uint)chars.Length, out _)
                ? Encoding.Unicode.GetString(chars)
                : string.Empty;
        }

        private void WriteDetails(string line)
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(this.logPath) ?? string.Empty);
                File.AppendAllText(this.logPath, line + Environment.NewLine);
            }
            catch (IOException)
            {
                // the file is only for diagnosis; a locked file must not stop the plugin.
            }
        }

        private string Signature(IntPtr process, IntPtr element, float width, float height)
        {
            var text = string.Create(CultureInfo.InvariantCulture, $"{width:0}x{height:0}");
            var children = this.Children(process, element);
            for (var i = 0; i < children.Count && i < 6; i++)
            {
                if (this.TryRead(process, children[i]))
                {
                    var w = BitConverter.ToSingle(this.buffer, SizeOffset);
                    var h = BitConverter.ToSingle(this.buffer, SizeOffset + 4);
                    text += string.Create(CultureInfo.InvariantCulture, $"|{w:0}x{h:0}");
                }
            }

            return text;
        }

        private bool TryReadVisible(IntPtr process, IntPtr element, out float width, out float height)
        {
            width = 0;
            height = 0;
            if (!this.TryRead(process, element) || (BitConverter.ToUInt32(this.buffer, FlagsOffset) & VisibleMask) == 0)
            {
                return false;
            }

            width = BitConverter.ToSingle(this.buffer, SizeOffset);
            height = BitConverter.ToSingle(this.buffer, SizeOffset + 4);
            return float.IsFinite(width) && float.IsFinite(height);
        }

        private bool TryRead(IntPtr process, IntPtr element)
        {
            return element != IntPtr.Zero &&
                   ReadProcessMemory(process, element, this.buffer, ReadSize, out _) &&
                   BitConverter.ToInt64(this.buffer, SelfOffset) == element.ToInt64();
        }

        private List<IntPtr> Children(IntPtr process, IntPtr element)
        {
            var result = new List<IntPtr>();
            if (!this.TryRead(process, element))
            {
                return result;
            }

            var first = BitConverter.ToInt64(this.buffer, ChildrenOffset);
            var last = BitConverter.ToInt64(this.buffer, ChildrenOffset + 8);
            var count = (last - first) / 8;
            if (first < 0x10000 || count <= 0 || count > 400)
            {
                return result;
            }

            var pointers = new byte[count * 8];
            if (ReadProcessMemory(process, (IntPtr)first, pointers, (uint)pointers.Length, out _))
            {
                for (var i = 0; i < count; i++)
                {
                    result.Add((IntPtr)BitConverter.ToInt64(pointers, i * 8));
                }
            }

            return result;
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr OpenProcess(uint desiredAccess, bool inheritHandle, int processId);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool CloseHandle(IntPtr handle);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool ReadProcessMemory(IntPtr process, IntPtr address, byte[] buffer, uint size, out int read);
    }
}
