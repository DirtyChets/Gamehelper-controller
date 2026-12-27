// <copyright file="PadForgeClient.cs" company="PlaceholderCompany">
// Copyright (c) PlaceholderCompany. All rights reserved.
// </copyright>

namespace AutoHotKeyTrigger
{
    using System;
    using System.Collections.Generic;
    using System.Diagnostics;
    using System.Globalization;
    using System.IO;
    using System.IO.Pipes;
    using System.Linq;
    using System.Security.Principal;
    using System.Text;
    using System.Threading;
    using System.Threading.Channels;
    using System.Threading.Tasks;
    using GameHelper;

    /// <summary>
    ///     Minimal client for PadForge's Automation named pipe (protocol 1, plain units).
    ///     It lets rules press gamepad buttons while GameHelper is in controller mode, and lets the
    ///     UI learn which button the user pressed ("press to bind").
    ///     Needs PadForge running with Automation enabled at the "Send Inputs" level.
    ///     Everything runs on a background task; the public methods are safe to call from the UI thread.
    /// </summary>
    public static class PadForgeClient
    {
        private const string PipeName = "PadForge.Automation";
        private const int TapMs = 50;
        private const int BindTimeoutSeconds = 30;

        private static readonly object Gate = new();
        private static readonly Random Rand = new();
        private static readonly Stopwatch DelayBetweenTaps = Stopwatch.StartNew();
        private static readonly UTF8Encoding Utf8 = new(false);
        private static readonly Dictionary<string, Pending> PendingRequests = new();
        private static readonly Dictionary<string, Dictionary<string, string>> Caps = new();
        private static readonly List<string> SubscribedIds = new();
        private static readonly Dictionary<string, Trigger> Triggers = new();
        private static string triggerSignature = string.Empty;
        private static volatile bool syncingTriggers;
        private static long dashBusyUntil;

        private static CancellationTokenSource? cts;
        private static Channel<string>? outbox;
        private static int nextTag;
        private static volatile bool connected;
        private static volatile string status = "Not started (starts in controller mode, or when you click Bind).";
        private static volatile string lastError = string.Empty;
        private static IReadOnlyList<PadDevice> devices = Array.Empty<PadDevice>();

        private static object? bindOwner;
        private static PadBinding? bindResult;
        private static volatile bool binding;
        private static volatile string bindDeviceName = string.Empty;
        private static DateTime bindStarted = DateTime.MinValue;

        /// <summary>Gets a value indicating whether the pipe is connected and PadForge accepted the hello.</summary>
        public static bool IsConnected => connected;

        /// <summary>Gets a human readable connection status.</summary>
        public static string Status => status;

        /// <summary>Gets the last error line PadForge sent (for example a refused tap).</summary>
        public static string LastError => lastError;

        /// <summary>
        ///     Gets or sets the device ("Name (type)", see <see cref="BindableDevices" />) that binding listens to.
        ///     Empty means every pad-like device.
        /// </summary>
        public static string BindDeviceName
        {
            get => bindDeviceName;
            set => bindDeviceName = value ?? string.Empty;
        }

        /// <summary>Gets the online pad-like devices PadForge currently lists, as "Name (type)".</summary>
        /// <returns>device labels.</returns>
        public static List<string> BindableDevices()
        {
            return devices.Where(d => d.Online && IsPadLike(d)).Select(DeviceLabel).ToList();
        }

        /// <summary>
        ///     Starts the background connection (if it isn't running) and returns whether it is connected right now.
        /// </summary>
        /// <returns>true if connected.</returns>
        public static bool EnsureStartedAndConnected()
        {
            EnsureStarted();
            return connected;
        }

        /// <summary>Starts the background connection if it isn't running.</summary>
        public static void EnsureStarted()
        {
            if (cts != null)
            {
                return;
            }

            lock (Gate)
            {
                if (cts != null)
                {
                    return;
                }

                cts = new CancellationTokenSource();
                var token = cts.Token;
                status = "Connecting to PadForge...";
                _ = Task.Run(() => RunAsync(token));
            }
        }

        /// <summary>Stops the background connection.</summary>
        public static void Stop()
        {
            CancellationTokenSource? old;
            lock (Gate)
            {
                old = cts;
                cts = null;
                binding = false;
                bindOwner = null;
                bindResult = null;
            }

            connected = false;
            status = "Stopped.";
            try
            {
                old?.Cancel();
                old?.Dispose();
            }
            catch (ObjectDisposedException)
            {
            }
        }

        /// <summary>
        ///     Presses the bound control for a short time on PadForge's own clock.
        ///     Shares the same minimum delay between presses as <c>MiscHelper.KeyUp</c>.
        /// </summary>
        /// <param name="binding">control to press.</param>
        /// <returns>true if the press was sent.</returns>
        public static bool Tap(PadBinding binding)
        {
            var box = outbox;
            if (!connected || box == null)
            {
                return false;
            }

            if (DelayBetweenTaps.ElapsedMilliseconds < Core.GHSettings.KeyPressTimeout + (Rand.Next() % 10))
            {
                return false;
            }

            var id = ResolveDeviceId(binding);
            if (id == null)
            {
                lastError = $"Bound gamepad '{binding.DeviceName}' is not in PadForge's device list.";
                return false;
            }

            DelayBetweenTaps.Restart();
            return box.Writer.TryWrite(
                $"own {id} {binding.Control}={binding.Value} in=0\nrel {id} {binding.Control} in={TapMs}\n");
        }

        /// <summary>
        ///     Presses the bound control while the right (aim) stick is held opposite to the left (movement) stick,
        ///     so a skill that jumps away from the aim direction carries the character forward.
        /// </summary>
        /// <param name="binding">control to press.</param>
        /// <param name="holdMs">how long the reversed aim stays after the press.</param>
        /// <returns>true if the sequence was started.</returns>
        public static bool Dash(PadBinding binding, int holdMs)
        {
            var box = outbox;
            if (!connected || box == null || Environment.TickCount64 < Interlocked.Read(ref dashBusyUntil))
            {
                return false;
            }

            if (DelayBetweenTaps.ElapsedMilliseconds < Core.GHSettings.KeyPressTimeout + (Rand.Next() % 10))
            {
                return false;
            }

            var id = ResolveDeviceId(binding);
            if (id == null)
            {
                lastError = $"Bound gamepad '{binding.DeviceName}' is not in PadForge's device list.";
                return false;
            }

            DelayBetweenTaps.Restart();
            Interlocked.Exchange(ref dashBusyUntil, Environment.TickCount64 + holdMs + 150);
            var control = binding.Control;
            var value = binding.Value;
            _ = Task.Run(() => DashAsync(id, control, value, holdMs));
            return true;
        }

        /// <summary>
        ///     Tells the client which activation buttons to follow. A button with hide set is taken from the game
        ///     while it is followed. Call every frame; nothing is sent unless the list changed.
        /// </summary>
        /// <param name="wanted">activation controls.</param>
        public static void SyncTriggers(IReadOnlyList<(PadBinding Binding, bool Hide)> wanted)
        {
            if (!connected || syncingTriggers)
            {
                return;
            }

            var desired = new Dictionary<string, (PadBinding Binding, bool Hide)>();
            foreach (var (binding, hide) in wanted)
            {
                var id = ResolveDeviceId(binding);
                if (id == null)
                {
                    continue;
                }

                var key = TriggerKey(id, binding);
                desired[key] = (binding, hide || (desired.TryGetValue(key, out var other) && other.Hide));
            }

            var signature = string.Join(";", desired.OrderBy(p => p.Key, StringComparer.Ordinal).Select(p => $"{p.Key}:{p.Value.Hide}"));
            if (signature == triggerSignature)
            {
                return;
            }

            syncingTriggers = true;
            _ = Task.Run(() => SyncTriggersAsync(desired, signature));
        }

        /// <summary>Is the activation button held, or was it just pressed.</summary>
        /// <param name="binding">activation control.</param>
        /// <returns>true if the rule should consider firing.</returns>
        public static bool IsTriggerActive(PadBinding binding)
        {
            var id = ResolveDeviceId(binding);
            if (id == null)
            {
                return false;
            }

            lock (Gate)
            {
                return Triggers.TryGetValue(TriggerKey(id, binding), out var t) &&
                       (t.Held || (t.PressedAt != 0 && Environment.TickCount64 - t.PressedAt < 250));
            }
        }

        /// <summary>Forgets a short press once a rule has acted on it.</summary>
        /// <param name="binding">activation control.</param>
        public static void ConsumeTrigger(PadBinding binding)
        {
            var id = ResolveDeviceId(binding);
            if (id == null)
            {
                return;
            }

            lock (Gate)
            {
                if (Triggers.TryGetValue(TriggerKey(id, binding), out var t))
                {
                    t.PressedAt = 0;
                }
            }
        }

        /// <summary>Starts listening for the next gamepad button/axis/hat press, on behalf of <paramref name="owner" />.</summary>
        /// <param name="owner">object that will collect the result.</param>
        public static void BeginBind(object owner)
        {
            EnsureStarted();
            lock (Gate)
            {
                bindOwner = owner;
                bindResult = null;
                binding = true;
                bindStarted = DateTime.UtcNow;
            }

            _ = Task.Run(SubscribeForBindAsync);
        }

        /// <summary>Stops listening for a press.</summary>
        /// <param name="owner">object that started the bind.</param>
        public static void CancelBind(object owner)
        {
            lock (Gate)
            {
                if (!ReferenceEquals(bindOwner, owner))
                {
                    return;
                }

                bindOwner = null;
                bindResult = null;
                binding = false;
            }

            UnsubscribeAll();
        }

        /// <summary>Gets a value indicating whether <paramref name="owner" /> is waiting for (or holding) a bind result.</summary>
        /// <param name="owner">object that started the bind.</param>
        /// <returns>true while binding.</returns>
        public static bool IsBinding(object owner)
        {
            lock (Gate)
            {
                return ReferenceEquals(bindOwner, owner) && (binding || bindResult != null);
            }
        }

        /// <summary>Returns the pressed control once the user pressed one, otherwise null.</summary>
        /// <param name="owner">object that started the bind.</param>
        /// <returns>the new binding or null.</returns>
        public static PadBinding? TakeBindResult(object owner)
        {
            lock (Gate)
            {
                if (!ReferenceEquals(bindOwner, owner) || bindResult == null)
                {
                    return null;
                }

                var result = bindResult;
                bindResult = null;
                bindOwner = null;
                return result;
            }
        }

        private static string? ResolveDeviceId(PadBinding b)
        {
            var list = devices;
            var exact = list.FirstOrDefault(d => d.Id == b.DeviceId);
            if (exact != null)
            {
                return exact.Id;
            }

            var byName = list.FirstOrDefault(d => d.Online && d.Name == b.DeviceName);
            return byName?.Id;
        }

        private static async Task RunAsync(CancellationToken ct)
        {
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    await SessionAsync(ct);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (Exception ex)
                {
                    status = ex.Message;
                }

                connected = false;
                try
                {
                    await Task.Delay(2000, ct);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
            }

            connected = false;
        }

        private static async Task SessionAsync(CancellationToken ct)
        {
            // The AHK library also checks that the pipe is owned by Administrators/SYSTEM before talking.
            // We only identify ourselves at the "Identification" level, so a fake pipe can't act as us.
            using var pipe = new NamedPipeClientStream(
                ".",
                PipeName,
                PipeDirection.InOut,
                PipeOptions.Asynchronous,
                TokenImpersonationLevel.Identification);
            status = "Connecting to PadForge...";
            try
            {
                await pipe.ConnectAsync(1000, ct);
            }
            catch (TimeoutException)
            {
                throw new IOException("PadForge is not running, or Automation is off (PadForge: Extras > Automation).");
            }

            var box = Channel.CreateUnbounded<string>(new UnboundedChannelOptions { SingleReader = true });
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var token = linked.Token;
            outbox = box;
            var writer = Task.Run(() => WriteLoopAsync(pipe, box, token), CancellationToken.None);
            var reader = Task.Run(() => ReadLoopAsync(pipe, token), CancellationToken.None);
            try
            {
                var hwnd = System.Diagnostics.Process.GetCurrentProcess().MainWindowHandle.ToInt64();
                var hello = $"hello name=\"GameHelper AutoHotKeyTrigger\" kind=script protocol=1 units=plain hwnd={hwnd} level=send-inputs";
                status = "Waiting for PadForge to accept GameHelper (check PadForge for a prompt)...";
                var (final, _) = await RequestAsync(hello, 150000, token);
                var answer = Parse(final.Length > 2 ? final[2..] : string.Empty);
                if (answer.Pairs.TryGetValue("consent", out var consent) && consent == "waiting")
                {
                    status = "PadForge is asking you to allow GameHelper. Answer its prompt.";
                }

                await RefreshDevicesAsync(token);
                connected = true;
                status = "Connected to PadForge.";
                lastError = string.Empty;

                var sinceRefresh = Stopwatch.StartNew();
                while (!token.IsCancellationRequested && !reader.IsCompleted && !writer.IsCompleted)
                {
                    box.Writer.TryWrite("beat");
                    if (sinceRefresh.ElapsedMilliseconds > 3000)
                    {
                        sinceRefresh.Restart();
                        _ = RefreshDevicesAsync(token).ContinueWith(t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
                    }

                    CheckBindTimeout();
                    await Task.Delay(31, token);
                }

                if (!ct.IsCancellationRequested)
                {
                    status = "PadForge closed the connection. Retrying...";
                }
            }
            finally
            {
                connected = false;
                outbox = null;
                lock (Gate)
                {
                    PendingRequests.Clear();
                    SubscribedIds.Clear();
                    Triggers.Clear();
                    triggerSignature = string.Empty;
                }

                linked.Cancel();
                box.Writer.TryComplete();
                try
                {
                    await Task.WhenAll(writer, reader);
                }
                catch (Exception)
                {
                    // the pipe is gone, nothing to clean up.
                }
            }
        }

        private static async Task WriteLoopAsync(NamedPipeClientStream pipe, Channel<string> box, CancellationToken token)
        {
            try
            {
                await foreach (var text in box.Reader.ReadAllAsync(token))
                {
                    var line = text.EndsWith('\n') ? text : text + "\n";
                    await pipe.WriteAsync(Utf8.GetBytes(line), token);
                }
            }
            catch (OperationCanceledException)
            {
            }
            catch (IOException)
            {
            }
        }

        private static async Task ReadLoopAsync(NamedPipeClientStream pipe, CancellationToken token)
        {
            try
            {
                using var reader = new StreamReader(pipe, Utf8, false, 4096, true);
                while (!token.IsCancellationRequested)
                {
                    var line = await reader.ReadLineAsync(token);
                    if (line == null)
                    {
                        return;
                    }

                    HandleLine(line);
                }
            }
            catch (OperationCanceledException)
            {
            }
            catch (IOException)
            {
            }
        }

        private static void HandleLine(string line)
        {
            if (line.StartsWith("e ", StringComparison.Ordinal))
            {
                HandleEvent(line);
                return;
            }

            var tag = string.Empty;
            if (line.StartsWith('@'))
            {
                var space = line.IndexOf(' ');
                tag = space < 0 ? line : line[..space];
                line = space < 0 ? string.Empty : line[(space + 1)..];
            }

            Pending? request = null;
            if (tag.Length > 0)
            {
                lock (Gate)
                {
                    PendingRequests.TryGetValue(tag, out request);
                }
            }

            if (request == null)
            {
                if (line.StartsWith("err ", StringComparison.Ordinal))
                {
                    lastError = line;
                }

                return;
            }

            if (line == "ok" || line.StartsWith("ok ", StringComparison.Ordinal) || line.StartsWith("err ", StringComparison.Ordinal))
            {
                request.Final.TrySetResult(line);
            }
            else
            {
                request.Rows.Add(line);
            }
        }

        private static async Task<(string Final, List<string> Rows)> RequestAsync(string line, int timeoutMs, CancellationToken token)
        {
            var box = outbox ?? throw new InvalidOperationException("Not connected to PadForge.");
            var request = new Pending();
            string tag;
            lock (Gate)
            {
                tag = "@" + (++nextTag).ToString(CultureInfo.InvariantCulture);
                PendingRequests[tag] = request;
            }

            try
            {
                box.Writer.TryWrite(tag + " " + line);
                var done = await Task.WhenAny(request.Final.Task, Task.Delay(timeoutMs, token));
                if (done != request.Final.Task)
                {
                    token.ThrowIfCancellationRequested();
                    throw new TimeoutException("PadForge did not answer.");
                }

                var final = request.Final.Task.Result;
                if (final.StartsWith("err ", StringComparison.Ordinal))
                {
                    throw new InvalidOperationException("PadForge refused: " + final);
                }

                return (final, request.Rows);
            }
            finally
            {
                lock (Gate)
                {
                    PendingRequests.Remove(tag);
                }
            }
        }

        private static async Task RefreshDevicesAsync(CancellationToken token)
        {
            var (_, rows) = await RequestAsync("devices", 10000, token);
            var list = new List<PadDevice>();
            foreach (var row in rows)
            {
                var parsed = Parse(row);
                if (parsed.Words.Count == 0 || parsed.Words[0] != "device")
                {
                    continue;
                }

                list.Add(new PadDevice
                {
                    Id = parsed.Get("id"),
                    Name = parsed.Get("name"),
                    Type = parsed.Get("type"),
                    Online = parsed.Get("online") == "1",
                });
            }

            devices = list;
        }

        private static async Task LoadCapsAsync(string deviceId, CancellationToken token)
        {
            var (_, rows) = await RequestAsync("caps " + deviceId, 10000, token);
            var map = new Dictionary<string, string>();
            foreach (var row in rows)
            {
                var parsed = Parse(row);
                if (parsed.Words.Count == 0)
                {
                    continue;
                }

                var kind = parsed.Words[0];
                if (kind is not ("button" or "axis" or "hat"))
                {
                    continue;
                }

                if (!int.TryParse(parsed.Get("index"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var index))
                {
                    continue;
                }

                var k = kind[0];
                var script = parsed.Get("script");
                map[$"{k}{index}"] = script.Length > 0 ? script : Numbered(k, index);
            }

            lock (Gate)
            {
                Caps[deviceId] = map;
            }
        }

        private static string Numbered(char kind, int index)
        {
            return kind switch
            {
                'b' => "Button" + index,
                'h' => "Hat" + index,
                _ => index >= 24 ? "Slider" + (index - 24) : "Axis" + index,
            };
        }

        private static string ControlName(string deviceId, char kind, int index)
        {
            lock (Gate)
            {
                if (Caps.TryGetValue(deviceId, out var map) && map.TryGetValue($"{kind}{index}", out var name))
                {
                    return name;
                }
            }

            return Numbered(kind, index);
        }

        private static string DeviceLabel(PadDevice d)
        {
            return $"{d.Name} ({d.Type})";
        }

        private static bool IsPadLike(PadDevice d)
        {
            return !(d.Type.Equals("keyboard", StringComparison.OrdinalIgnoreCase) ||
                     d.Type.Equals("mouse", StringComparison.OrdinalIgnoreCase) ||
                     d.Type.Equals("program", StringComparison.OrdinalIgnoreCase));
        }

        private static async Task SubscribeForBindAsync()
        {
            try
            {
                var token = cts?.Token ?? CancellationToken.None;
                for (var i = 0; i < 50 && !connected; i++)
                {
                    await Task.Delay(100, token);
                }

                if (!connected)
                {
                    binding = false;
                    return;
                }

                await RefreshDevicesAsync(token);
                foreach (var d in devices.Where(x => x.Online && IsPadLike(x) && (bindDeviceName.Length == 0 || DeviceLabel(x) == bindDeviceName)))
                {
                    if (!binding)
                    {
                        break;
                    }

                    await LoadCapsAsync(d.Id, token);
                    await RequestAsync($"sub {d.Id} state", 10000, token);
                    lock (Gate)
                    {
                        SubscribedIds.Add(d.Id);
                    }
                }

                if (!binding)
                {
                    UnsubscribeAll();
                }
            }
            catch (Exception ex)
            {
                lastError = ex.Message;
            }
        }

        private static void UnsubscribeAll()
        {
            string[] ids;
            lock (Gate)
            {
                ids = SubscribedIds.ToArray();
                SubscribedIds.Clear();
            }

            var box = outbox;
            if (box == null)
            {
                return;
            }

            foreach (var id in ids)
            {
                // only the bind listener: activation buttons of the same device stay followed.
                box.Writer.TryWrite($"unsub {id} state");
            }
        }

        private static void CheckBindTimeout()
        {
            if (!binding || (DateTime.UtcNow - bindStarted).TotalSeconds < BindTimeoutSeconds)
            {
                return;
            }

            lock (Gate)
            {
                binding = false;
                bindOwner = null;
                bindResult = null;
            }

            UnsubscribeAll();
        }

        private static string HatDirection(double degrees)
        {
            // nearest of 8 points, a diagonal gives its first word.
            string[] names = { "Up", "Up", "Right", "Right", "Down", "Down", "Left", "Up" };
            var point = ((int)Math.Round(degrees / 45.0)) % 8;
            return names[point];
        }

        private static string TriggerKey(string deviceId, PadBinding b)
        {
            return $"{deviceId}|{b.Control}|{b.Value}";
        }

        private static async Task SyncTriggersAsync(Dictionary<string, (PadBinding Binding, bool Hide)> desired, string signature)
        {
            var box = outbox;
            try
            {
                var token = cts?.Token ?? CancellationToken.None;
                if (box == null)
                {
                    return;
                }

                List<Trigger> gone;
                lock (Gate)
                {
                    gone = Triggers.Values
                        .Where(t => !desired.TryGetValue(t.Key, out var d) || d.Hide != t.Hide)
                        .ToList();
                    foreach (var t in gone)
                    {
                        Triggers.Remove(t.Key);
                    }
                }

                foreach (var t in gone)
                {
                    box.Writer.TryWrite($"unsub {t.DeviceId} {t.Unsubscribe}");
                }

                foreach (var (key, wanted) in desired)
                {
                    lock (Gate)
                    {
                        if (Triggers.ContainsKey(key))
                        {
                            continue;
                        }
                    }

                    var id = ResolveDeviceId(wanted.Binding);
                    if (id == null)
                    {
                        continue;
                    }

                    await EnsureCapsAsync(id, token);
                    var control = wanted.Binding.Control;
                    var trigger = new Trigger { Key = key, DeviceId = id, Hide = wanted.Hide };
                    var line = $"sub {id} {control}";
                    if (TryFindControl(id, control, out var kind, out var index))
                    {
                        trigger.Kind = kind;
                        trigger.Index = index;
                        if (kind == 'a')
                        {
                            line += wanted.Binding.Value.StartsWith('-') ? " below=-50%" : " above=50%";
                        }
                    }
                    else
                    {
                        // a hat direction, such as DPadUp.
                        var direction = new[] { "Up", "Right", "Down", "Left" }
                            .FirstOrDefault(d => control.EndsWith(d, StringComparison.OrdinalIgnoreCase));
                        if (direction == null || !TryFindControl(id, control[..^direction.Length], out kind, out index) || kind != 'h')
                        {
                            lastError = $"'{control}' was not found on the gamepad. Bind the activation button again.";
                            continue;
                        }

                        trigger.Kind = 'h';
                        trigger.Index = index;
                        trigger.Direction = direction;
                    }

                    if (wanted.Hide)
                    {
                        line += " claim";
                    }

                    // registered first, so a press right after the subscription is not lost.
                    lock (Gate)
                    {
                        Triggers[key] = trigger;
                    }

                    var (final, _) = await RequestAsync(line, 10000, token);
                    trigger.Unsubscribe = trigger.Kind == 'a' ? "line=" + final[2..].Trim() : control;
                }
            }
            catch (Exception ex)
            {
                lastError = ex.Message;
            }
            finally
            {
                // also remembered after a failure, so a refused subscription is not retried every frame.
                // Not after a reconnect: the new connection has to subscribe again.
                if (ReferenceEquals(box, outbox))
                {
                    triggerSignature = signature;
                }

                syncingTriggers = false;
            }
        }

        private static async Task EnsureCapsAsync(string deviceId, CancellationToken token)
        {
            lock (Gate)
            {
                if (Caps.ContainsKey(deviceId))
                {
                    return;
                }
            }

            await LoadCapsAsync(deviceId, token);
        }

        private static bool TryFindControl(string deviceId, string name, out char kind, out int index)
        {
            kind = '\0';
            index = -1;
            lock (Gate)
            {
                if (!Caps.TryGetValue(deviceId, out var map))
                {
                    return false;
                }

                foreach (var (key, value) in map)
                {
                    if (value.Equals(name, StringComparison.OrdinalIgnoreCase))
                    {
                        kind = key[0];
                        index = int.Parse(key.AsSpan(1), NumberStyles.Integer, CultureInfo.InvariantCulture);
                        return true;
                    }
                }
            }

            return false;
        }

        private static async Task DashAsync(string id, string control, string value, int holdMs)
        {
            try
            {
                var token = cts?.Token ?? CancellationToken.None;
                await EnsureCapsAsync(id, token);
                var aim = string.Empty;
                if (TryFindControl(id, "LeftX", out _, out var xIndex) && TryFindControl(id, "LeftY", out _, out var yIndex))
                {
                    // read gives the pad's own state, so the stick is where the player holds it.
                    var (final, _) = await RequestAsync("read " + id, 500, token);
                    var axes = Parse(final.Length > 3 ? final[3..] : string.Empty).Get("a").Split(',');
                    if (TryAxis(axes, xIndex, out var x) && TryAxis(axes, yIndex, out var y))
                    {
                        var length = Math.Sqrt((x * x) + (y * y));
                        if (length >= 25)
                        {
                            var ax = (-x * 100 / length).ToString("0.#", CultureInfo.InvariantCulture);
                            var ay = (-y * 100 / length).ToString("0.#", CultureInfo.InvariantCulture);
                            aim = $"own {id} RightX={ax}% RightY={ay}% in=0\n";
                        }
                    }
                }
                else
                {
                    lastError = "This gamepad has no LeftX/LeftY sticks, so the skill was pressed without reversing the aim.";
                }

                // standing still: press without touching the aim.
                var lead = aim.Length > 0 ? 40 : 0;
                var text = aim +
                    $"own {id} {control}={value} in={lead}\n" +
                    $"rel {id} {control} in={lead + TapMs}\n";
                if (aim.Length > 0)
                {
                    text += $"rel {id} RightX RightY in={lead + holdMs}\n";
                }

                outbox?.Writer.TryWrite(text);
            }
            catch (Exception ex)
            {
                lastError = ex.Message;
            }
        }

        private static bool TryAxis(string[] axes, int index, out double value)
        {
            value = 0;
            return index >= 0 && index < axes.Length &&
                   double.TryParse(axes[index].TrimEnd('%'), NumberStyles.Float, CultureInfo.InvariantCulture, out value);
        }

        private static void HandleTriggerEvent(string[] w)
        {
            // e <b|h|x> <deviceId> <index> <value> [line]
            if (w.Length < 5 || !int.TryParse(w[3], NumberStyles.Integer, CultureInfo.InvariantCulture, out var index))
            {
                return;
            }

            var kind = w[1] == "x" ? 'a' : w[1].Length == 1 ? w[1][0] : '\0';
            lock (Gate)
            {
                foreach (var t in Triggers.Values)
                {
                    if (t.Kind != kind || t.Index != index || t.DeviceId != w[2])
                    {
                        continue;
                    }

                    bool down;
                    if (kind == 'h')
                    {
                        down = double.TryParse(w[4], NumberStyles.Float, CultureInfo.InvariantCulture, out var degrees) &&
                               degrees >= 0 && HatHolds(degrees, t.Direction);
                    }
                    else
                    {
                        down = w[4] == "1";
                    }

                    if (down && !t.Held)
                    {
                        t.PressedAt = Environment.TickCount64;
                    }

                    t.Held = down;
                }
            }
        }

        private static bool HatHolds(double degrees, string direction)
        {
            var target = direction switch { "Up" => 0, "Right" => 90, "Down" => 180, _ => 270 };
            var difference = Math.Abs(((degrees - target + 540) % 360) - 180);
            return difference <= 46;
        }

        private static void HandleEvent(string line)
        {
            HandleTriggerEvent(line.Split(' ', StringSplitOptions.RemoveEmptyEntries));
            if (!binding)
            {
                return;
            }

            // e <b|h|a> <deviceId> <index> <value>
            var w = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (w.Length < 5 || !int.TryParse(w[3], NumberStyles.Integer, CultureInfo.InvariantCulture, out var index))
            {
                return;
            }

            var id = w[2];
            string control;
            string value;
            string display;
            switch (w[1])
            {
                case "b":
                    if (w[4] != "1")
                    {
                        return;
                    }

                    control = ControlName(id, 'b', index);
                    value = "1";
                    display = control;
                    break;
                case "h":
                    if (!double.TryParse(w[4], NumberStyles.Float, CultureInfo.InvariantCulture, out var degrees) || degrees < 0)
                    {
                        return;
                    }

                    var hat = ControlName(id, 'h', index);
                    var direction = HatDirection(degrees);
                    control = hat + direction;
                    value = "1";
                    display = $"{hat} {direction}";
                    break;
                case "a":
                    if (!double.TryParse(w[4], NumberStyles.Float, CultureInfo.InvariantCulture, out var amount) || Math.Abs(amount) < 70)
                    {
                        return;
                    }

                    control = ControlName(id, 'a', index);
                    value = amount > 0 ? "100%" : "-100%";
                    display = amount > 0 ? control : control + " (-)";
                    break;
                default:
                    return;
            }

            var device = devices.FirstOrDefault(d => d.Id == id);
            lock (Gate)
            {
                if (!binding)
                {
                    return;
                }

                bindResult = new PadBinding
                {
                    DeviceId = id,
                    DeviceName = device?.Name ?? id,
                    Control = control,
                    Value = value,
                    Display = display,
                };
                binding = false;
            }

            UnsubscribeAll();
        }

        private static ParsedLine Parse(string line)
        {
            var result = new ParsedLine();
            var i = 0;
            var n = line.Length;
            while (i < n)
            {
                while (i < n && line[i] == ' ')
                {
                    i++;
                }

                if (i >= n || line[i] == '{')
                {
                    break;
                }

                var key = string.Empty;
                var hasKey = false;
                var value = new StringBuilder();
                var quoted = false;
                while (i < n && (quoted || line[i] != ' '))
                {
                    var c = line[i];
                    if (quoted)
                    {
                        var next = i + 1 < n ? line[i + 1] : '\0';
                        if (c == '\\' && (next == '"' || next == '\\'))
                        {
                            value.Append(next);
                            i += 2;
                            continue;
                        }

                        if (c == '"')
                        {
                            quoted = false;
                        }
                        else
                        {
                            value.Append(c);
                        }
                    }
                    else if (c == '"')
                    {
                        quoted = true;
                    }
                    else if (c == '=' && !hasKey)
                    {
                        key = value.ToString();
                        value.Clear();
                        hasKey = true;
                    }
                    else
                    {
                        value.Append(c);
                    }

                    i++;
                }

                if (hasKey)
                {
                    result.Pairs[key] = value.ToString();
                }
                else
                {
                    result.Words.Add(value.ToString());
                }
            }

            return result;
        }

        private sealed class Trigger
        {
            public string Key = string.Empty;
            public string DeviceId = string.Empty;
            public string Unsubscribe = string.Empty;
            public string Direction = string.Empty;
            public char Kind;
            public int Index;
            public bool Hide;
            public bool Held;
            public long PressedAt;
        }

        private sealed class Pending
        {
            public List<string> Rows { get; } = new();

            public TaskCompletionSource<string> Final { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        private sealed class PadDevice
        {
            public string Id = string.Empty;
            public string Name = string.Empty;
            public string Type = string.Empty;
            public bool Online;
        }

        private sealed class ParsedLine
        {
            public List<string> Words { get; } = new();

            public Dictionary<string, string> Pairs { get; } = new(StringComparer.OrdinalIgnoreCase);

            public string Get(string key)
            {
                return this.Pairs.TryGetValue(key, out var value) ? value : string.Empty;
            }
        }
    }
}
