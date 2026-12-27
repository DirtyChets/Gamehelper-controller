// <copyright file="UiRootScanner.cs" company="None">
// Copyright (c) None. All rights reserved.
// </copyright>

namespace Radar
{
    using System;
    using System.Collections.Generic;
    using System.Globalization;
    using System.Runtime.InteropServices;
    using System.Text;
    using GameHelper;

    /// <summary>
    /// Debug helper: lists the direct children of the in-game UI root so the right child index
    /// can be found (e.g. for the map parent in controller mode).
    /// Uses its own read-only process handle because GameHelper's handle is not public.
    /// </summary>
    internal static class UiRootScanner
    {
        private const int UiElementChildrenOffset = 0x10;
        private const int UiElementFlagsOffset = 0x168;
        private const int UiElementSelfOffset = 0x08;
        private const uint IsVisibleMask = 0x800;
        private const uint ProcessVmRead = 0x0010;
        private const uint ProcessQueryInformation = 0x0400;

        internal static string Scan(IntPtr root)
        {
            if (root == IntPtr.Zero)
            {
                return "UI root address is 0x0.";
            }

            var pid = (int)Core.Process.Pid;
            if (pid == 0)
            {
                return "Game process not found.";
            }

            var handle = OpenProcess(ProcessVmRead | ProcessQueryInformation, false, pid);
            if (handle == IntPtr.Zero)
            {
                return "Could not open the game process for reading.";
            }

            try
            {
                var sb = new StringBuilder();
                sb.AppendLine($"controller={Core.GHSettings.EnableControllerMode} root=0x{root.ToInt64():X}");
                if (!TryReadChildren(handle, root, out var children))
                {
                    return sb.AppendLine("root has no readable children").ToString();
                }

                sb.AppendLine($"root children: {children.Count}");
                for (var i = 0; i < children.Count; i++)
                {
                    var addr = children[i];
                    if (addr == IntPtr.Zero)
                    {
                        sb.AppendLine($"[{i}] null");
                        continue;
                    }

                    var hasKids = TryReadChildren(handle, addr, out var kids);
                    var kidCount = hasKids ? kids.Count : 0;
                    var selfOk = TryReadPtr(handle, addr + UiElementSelfOffset, out var self) && self == addr;
                    var line = $"[{i}] 0x{addr.ToInt64():X} children={kidCount} visible={IsVisible(handle, addr)} self={(selfOk ? "ok" : "BAD")}";
                    if (hasKids && kidCount is > 0 and <= 4)
                    {
                        var sub = new List<string>();
                        for (var j = 0; j < kidCount; j++)
                        {
                            if (kids[j] == IntPtr.Zero)
                            {
                                sub.Add($"{j}:null");
                                continue;
                            }

                            var subKids = TryReadChildren(handle, kids[j], out var sk) ? sk.Count : 0;
                            sub.Add($"{j}:kids={subKids},vis={IsVisible(handle, kids[j])}");
                        }

                        line += "  { " + string.Join(" | ", sub) + " }";
                    }

                    sb.AppendLine(line);
                }

                return sb.ToString();
            }
            finally
            {
                CloseHandle(handle);
            }
        }

        /// <summary>
        /// Walks the UI tree below the root (breadth first, limited depth) and lists elements whose memory
        /// looks like a map element: a zoom value at +0x394 in a sane range, plus a large size at +0x270.
        /// The printed path is the child index chain from the root (e.g. 12/0/1).
        /// This is a heuristic and can list a few false positives.
        /// </summary>
        internal static string ScanForMaps(IntPtr root)
        {
            if (root == IntPtr.Zero)
            {
                return "UI root address is 0x0.";
            }

            var pid = (int)Core.Process.Pid;
            if (pid == 0)
            {
                return "Game process not found.";
            }

            var handle = OpenProcess(ProcessVmRead | ProcessQueryInformation, false, pid);
            if (handle == IntPtr.Zero)
            {
                return "Could not open the game process for reading.";
            }

            const int ReadSize = 0x3A0;
            const int MaxDepth = 5;
            const int MaxNodes = 12000;
            try
            {
                var sb = new StringBuilder();
                sb.AppendLine($"map-like scan, controller={Core.GHSettings.EnableControllerMode} root=0x{root.ToInt64():X}");
                var queue = new Queue<(IntPtr Addr, string Path, int Depth)>();
                var visited = new HashSet<IntPtr>();
                queue.Enqueue((root, string.Empty, 0));
                var nodes = 0;
                var found = 0;
                var buf = new byte[ReadSize];
                while (queue.Count > 0 && nodes < MaxNodes && found < 60)
                {
                    var (addr, path, depth) = queue.Dequeue();
                    if (addr == IntPtr.Zero || !visited.Add(addr))
                    {
                        continue;
                    }

                    if (!ReadProcessMemory(handle, addr, buf, ReadSize, out _) ||
                        BitConverter.ToInt64(buf, UiElementSelfOffset) != addr.ToInt64())
                    {
                        continue;
                    }

                    nodes++;
                    var sizeX = BitConverter.ToSingle(buf, 0x270);
                    var sizeY = BitConverter.ToSingle(buf, 0x274);
                    var zoom = BitConverter.ToSingle(buf, 0x394);
                    var shiftX = BitConverter.ToSingle(buf, 0x350);
                    var shiftY = BitConverter.ToSingle(buf, 0x354);
                    var defX = BitConverter.ToSingle(buf, 0x358);
                    var defY = BitConverter.ToSingle(buf, 0x35C);
                    var flags = BitConverter.ToUInt32(buf, UiElementFlagsOffset);
                    if (depth > 0 &&
                        float.IsFinite(zoom) && zoom is >= 0.1f and <= 4f &&
                        float.IsFinite(sizeX) && float.IsFinite(sizeY) && sizeX >= 50f && sizeY >= 50f && sizeX < 10000f && sizeY < 10000f &&
                        float.IsFinite(shiftX) && float.IsFinite(shiftY) && Math.Abs(shiftX) < 100000f && Math.Abs(shiftY) < 100000f &&
                        float.IsFinite(defX) && float.IsFinite(defY) && Math.Abs(defX) < 100000f && Math.Abs(defY) < 100000f)
                    {
                        found++;
                        sb.AppendLine($"path {path} addr=0x{addr.ToInt64():X} zoom={zoom:0.###} size=({sizeX:0},{sizeY:0}) shift=({shiftX:0.#},{shiftY:0.#}) defShift=({defX:0.#},{defY:0.#}) selfVisible={(flags & IsVisibleMask) != 0}");
                    }

                    if (depth >= MaxDepth || !TryReadChildren(handle, addr, out var kids))
                    {
                        continue;
                    }

                    for (var i = 0; i < kids.Count; i++)
                    {
                        queue.Enqueue((kids[i], path.Length == 0 ? i.ToString() : $"{path}/{i}", depth + 1));
                    }
                }

                sb.AppendLine($"nodes visited: {nodes}, candidates: {found}");
                return sb.ToString();
            }
            finally
            {
                CloseHandle(handle);
            }
        }

        /// <summary>
        /// Lists the children of the element at the given path from the UI root (for example "2" or "22/2/4"),
        /// with the raw map-related fields of each child, so the real map elements can be told apart.
        /// An empty path lists the root's own children.
        /// </summary>
        internal static string DumpChildren(IntPtr root, string pathText)
        {
            if (root == IntPtr.Zero)
            {
                return "UI root address is 0x0.";
            }

            var path = new List<int>();
            foreach (var part in (pathText ?? string.Empty).Split(new[] { '/', ' ', ',' }, StringSplitOptions.RemoveEmptyEntries))
            {
                if (!int.TryParse(part, out var parsed) || parsed < 0)
                {
                    return $"Bad path '{pathText}'. Use numbers separated by / (for example 2 or 22/2/4).";
                }

                path.Add(parsed);
            }

            var pid = (int)Core.Process.Pid;
            if (pid == 0)
            {
                return "Game process not found.";
            }

            var handle = OpenProcess(ProcessVmRead | ProcessQueryInformation, false, pid);
            if (handle == IntPtr.Zero)
            {
                return "Could not open the game process for reading.";
            }

            try
            {
                var sb = new StringBuilder();
                sb.AppendLine($"controller={Core.GHSettings.EnableControllerMode} root=0x{root.ToInt64():X}");
                var current = root;
                var walked = string.Empty;
                foreach (var idx in path)
                {
                    if (!TryReadChildren(handle, current, out var step) || idx >= step.Count)
                    {
                        return sb.AppendLine($"path breaks: element '{walked}' has no child {idx}").ToString();
                    }

                    current = step[idx];
                    walked = walked.Length == 0 ? idx.ToString() : $"{walked}/{idx}";
                }

                sb.AppendLine($"path '{walked}' = {Describe(handle, current)}");
                if (!TryReadChildren(handle, current, out var children))
                {
                    return sb.AppendLine("(no children)").ToString();
                }

                for (var i = 0; i < children.Count; i++)
                {
                    sb.AppendLine(children[i] == IntPtr.Zero ? $"[{i}] null" : $"[{i}] {Describe(handle, children[i])}");
                }

                return sb.ToString();
            }
            finally
            {
                CloseHandle(handle);
            }
        }

        /// <summary>Reads the raw memory of one element into <paramref name="buffer"/>.</summary>
        internal static bool TryReadElement(IntPtr element, byte[] buffer)
        {
            var pid = (int)Core.Process.Pid;
            if (pid == 0 || element == IntPtr.Zero)
            {
                return false;
            }

            var handle = OpenProcess(ProcessVmRead | ProcessQueryInformation, false, pid);
            if (handle == IntPtr.Zero)
            {
                return false;
            }

            try
            {
                return ReadProcessMemory(handle, element, buffer, (uint)buffer.Length, out _);
            }
            finally
            {
                CloseHandle(handle);
            }
        }

        private static string Describe(IntPtr handle, IntPtr addr)
        {
            var buf = new byte[0x3A0];
            if (!ReadProcessMemory(handle, addr, buf, (uint)buf.Length, out _))
            {
                return $"0x{addr.ToInt64():X} unreadable";
            }

            var selfOk = BitConverter.ToInt64(buf, UiElementSelfOffset) == addr.ToInt64();
            var flags = BitConverter.ToUInt32(buf, UiElementFlagsOffset);
            var kids = TryReadChildren(handle, addr, out var list) ? list.Count : 0;
            return $"0x{addr.ToInt64():X} self={(selfOk ? "ok" : "BAD")} visible={(flags & IsVisibleMask) != 0} kids={kids} " +
                   $"size=({Num(buf, 0x270)},{Num(buf, 0x274)}) zoom={Num(buf, 0x394)} " +
                   $"shift=({Num(buf, 0x350)},{Num(buf, 0x354)}) defShift=({Num(buf, 0x358)},{Num(buf, 0x35C)})";
        }

        private static string Num(byte[] buffer, int offset)
        {
            var value = BitConverter.ToSingle(buffer, offset);
            return float.IsFinite(value) ? value.ToString("0.##", CultureInfo.InvariantCulture) : "?";
        }

        private static bool IsVisible(IntPtr handle, IntPtr element)
        {
            var buf = new byte[4];
            if (!ReadProcessMemory(handle, element + UiElementFlagsOffset, buf, 4, out _))
            {
                return false;
            }

            return (BitConverter.ToUInt32(buf, 0) & IsVisibleMask) != 0;
        }

        private static bool TryReadPtr(IntPtr handle, IntPtr address, out IntPtr value)
        {
            value = IntPtr.Zero;
            var buf = new byte[8];
            if (!ReadProcessMemory(handle, address, buf, 8, out _))
            {
                return false;
            }

            value = (IntPtr)BitConverter.ToInt64(buf, 0);
            return true;
        }

        private static bool TryReadChildren(IntPtr handle, IntPtr element, out List<IntPtr> children)
        {
            children = new List<IntPtr>();
            var buf = new byte[16];
            if (!ReadProcessMemory(handle, element + UiElementChildrenOffset, buf, 16, out _))
            {
                return false;
            }

            var first = BitConverter.ToInt64(buf, 0);
            var last = BitConverter.ToInt64(buf, 8);
            if (first < 0x10000 || first > 0x7FFFFFFFFFFFL || last < first)
            {
                return false;
            }

            var count = (last - first) / 8;
            if (count <= 0 || count > 400)
            {
                return false;
            }

            for (var i = 0; i < count; i++)
            {
                TryReadPtr(handle, (IntPtr)(first + (i * 8)), out var child);
                children.Add(child);
            }

            return true;
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr OpenProcess(uint dwDesiredAccess, bool bInheritHandle, int dwProcessId);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool CloseHandle(IntPtr hObject);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool ReadProcessMemory(
            IntPtr hProcess,
            IntPtr lpBaseAddress,
            byte[] lpBuffer,
            uint dwSize,
            out int lpNumberOfBytesRead);
    }
}
