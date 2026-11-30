using System.Reflection;
using System.ComponentModel;
using System.Diagnostics;
using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using DynamicIslandWin;
using DynamicIslandWin.Services;
using Microsoft.Diagnostics.Tracing;
using NAudio.CoreAudioApi;
using NAudio.Wave;
using MediaStatus = Windows.Media.Control.GlobalSystemMediaTransportControlsSessionPlaybackStatus;

internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        int checks = 0;
        void Check(bool result, string reason) { if (!result) throw new InvalidOperationException(reason); checks++; }
        if (args.Contains("--connected-devices"))
        {
            using var changed = new ManualResetEventSlim();
            using var observation = ConnectedDevices.Observe(changed.Set);
            Check(changed.Wait(TimeSpan.FromSeconds(8)), "Windows reports device watcher state changes");
            var devices = Task.Run(ConnectedDevices.ReadAsync).GetAwaiter().GetResult();
            Check(devices != null && devices.All(device => device.Name.Length > 0 && device.Percent is null or >= 0 and <= 100),
                "Windows returns valid information about connected peripherals");
            Console.WriteLine($"PASS: device watcher notified; Windows reports {devices!.Count} connected peripherals, including {devices.Count(device => device.Bluetooth)} Bluetooth devices. Battery readings: {devices.Count(device => device.Percent.HasValue)}. Disconnect targets: {devices.Count(device => device.CanDisconnect)}.");
            return 0;
        }
        Check(ConnectedDevices.ReadPercent((byte)0) == 0 && ConnectedDevices.ReadPercent((uint)100) == 100
            && ConnectedDevices.ReadPercent((byte)255) == null && ConnectedDevices.ReadPercent(-1) == null,
            "Unknown device battery values never render as a percentage");
        const string usbDevice = @"USB\VID_1234&PID_5678\DISCONNECT-TEST";
        Check(DeviceDisconnect.CanEjectUsb(usbDevice, 0x04, [])
            && !DeviceDisconnect.CanEjectUsb(usbDevice, 0, [])
            && !DeviceDisconnect.CanEjectUsb(usbDevice, 0x04, [@"USB\Class_09&SubClass_00"])
            && !DeviceDisconnect.CanEjectUsb(@"USB\VID_1234&PID_5678&MI_00\TEST", 0x04, [])
            && !DeviceDisconnect.CanEjectUsb(@"SWD\PRINTENUM\TEST", 0x04, []),
            "Safe eject requires a removable physical USB device, never a hub, an interface or a virtual queue");
        if (args.Contains("--player-volume")) return CheckPlayerVolume();
        if (args.Contains("--windows-volume-controls")) return CheckWindowsVolumeControls();
        if (args.Contains("--isolated-windows-volume")) return CheckIsolatedWindowsVolume();
        if (args.Contains("--volume-output-change")) return CheckVolumeOutputChange();
        if (args.Contains("--audio-mute-recovery")) return CheckAudioMuteRecovery();
        if (args.Contains("--brightness-hud")) return CheckBrightnessHud();
        if (args.Contains("--gemini-assistant")) return GeminiAssistantChecks.RunAsync().GetAwaiter().GetResult();
        if (args.Contains("--weather-gemini-settings")) return WeatherGeminiChecks.RunAsync().GetAwaiter().GetResult();
        if (args.Contains("--reminder-audio")) return CheckReminderAudio();
        if (args.Contains("--app-mixer")) return CheckAppMixer();
        if (args.Contains("--media-sessions")) return CheckMediaSessions(args);
        Check(MediaSources.MatchesDesktopPlayer("ru.yandex.desktop.music", "Яндекс Музыка")
            && MediaSources.MatchesDesktopPlayer("Spotify.exe", "Spotify")
            && MediaSources.MatchesDesktopPlayer("Chrome.Default", "chrome")
            && MediaSources.MatchesDesktopPlayer("MSEdge._crx_abc", "msedge")
            && MediaSources.MatchesDesktopPlayer("Firefox-12345", "firefox")
            && MediaSources.MatchesDesktopPlayer("BraveSoftware.Brave.Browser", "brave")
            && MediaSources.MatchesDesktopPlayer("OperaGXStable", "opera")
            && MediaSources.MatchesDesktopPlayer("Vivaldi.Default", "vivaldi")
            && MediaSources.MatchesDesktopPlayer("Yandex.Browser", "browser")
            && !MediaSources.MatchesDesktopPlayer("Chrome.Default", "chromedriver")
            && !MediaSources.MatchesDesktopPlayer("OtherChrome", "chrome"),
            "Player audio matches application IDs or executable names without matching unrelated processes");
        Check(MediaSessions.Priority(MediaStatus.Playing, false) > MediaSessions.Priority(MediaStatus.Paused, true)
            && MediaSessions.Priority(MediaStatus.Paused, true) > MediaSessions.Priority(MediaStatus.Opened, true)
            && MediaSessions.Priority(MediaStatus.Paused, false) == 0 && MediaSessions.Priority(MediaStatus.Closed, true) == 0
            && MediaSessions.Priority(MediaStatus.Stopped, true) == 0, "A playing browser takes precedence over idle sessions");
        Check(GeminiVoiceService.BuiltInVoices.Count == 30 && GeminiVoiceService.BuiltInVoices.Contains("Zephyr")
            && GeminiVoiceService.IsVoiceName("Future-Voice_1") && !GeminiVoiceService.IsVoiceName("wrong voice name"),
            "The Live voice catalogue includes 30 built-ins and accepts additional API names");
        using (var setup = JsonSerializer.SerializeToDocument(GeminiVoiceService.CreateSetup("test-model", "Future-Voice_1", "Спокойно и медленно", "ru")))
        {
            var value = setup.RootElement.GetProperty("setup");
            var speechConfig = value.GetProperty("generationConfig").GetProperty("speechConfig");
            string instruction = value.GetProperty("systemInstruction").GetProperty("parts")[0].GetProperty("text").GetString()!;
            Check(speechConfig.GetProperty("voiceConfig")
                .GetProperty("prebuiltVoiceConfig").GetProperty("voiceName").GetString() == "Future-Voice_1"
                && instruction.Contains("Спокойно и медленно"), "A custom voice name and speaking style are sent in the Live session setup");
            Check(instruction.Contains("только на русском языке") && !instruction.Contains("на языке пользователя")
                && !speechConfig.TryGetProperty("languageCode", out _), "The native audio model receives the Russian setting as a system instruction");
        }
        using (var setup = JsonSerializer.SerializeToDocument(GeminiVoiceService.CreateSetup("test-model", "Kore", "", "auto")))
        {
            string instruction = setup.RootElement.GetProperty("setup").GetProperty("systemInstruction").GetProperty("parts")[0].GetProperty("text").GetString()!;
            Check(instruction.Contains("на языке пользователя") && !instruction.Contains("только на русском языке"),
                "Automatic language selection follows the user’s language");
        }
        if (args.Contains("--discord-call"))
        {
            var monitor = new DiscordCallMonitor(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData));
            var active = monitor.Read();
            Console.WriteLine($"Discord desktop call detected: {active.HasValue}.");
            return 0;
        }
        if (args.Contains("--discord-mic-roundtrip"))
        {
            return Task.Run(() =>
            {
                var monitor = new DiscordCallMonitor(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData));
                var call = monitor.Read() ?? throw new InvalidOperationException("No active Discord call.");
                bool? ReadState()
                {
                    bool? value = null;
                    SpinWait.SpinUntil(() => (value = DiscordMicrophone.ReadMuted(call.ProcessName)).HasValue, 2000);
                    return value;
                }
                bool original = ReadState()
                    ?? throw new InvalidOperationException("Could not read the initial Discord microphone state.");
                try
                {
                    var first = DiscordMicrophone.ToggleMuted(call.ProcessName);
                    Console.WriteLine($"Discord microphone before={original}, first change={first}.");
                    Check(first.Confirmed && first.Muted == !original, $"Discord did not confirm the first change: {first}");
                    var second = DiscordMicrophone.ToggleMuted(call.ProcessName);
                    Console.WriteLine($"Discord microphone second change={second}.");
                    Check(second.Confirmed && second.Muted == original, $"Discord did not confirm the second change: {second}");
                }
                finally
                {
                    if (ReadState() == !original)
                        DiscordMicrophone.ToggleMuted(call.ProcessName);
                    Check(ReadState() == original, "Could not confirm restoration of the initial microphone state.");
                }
                Console.WriteLine("PASS: Discord confirmed both microphone changes in the active call and the initial state was restored.");
                return 0;
            }).GetAwaiter().GetResult();
        }
        if (args.Contains("--discord-audio"))
        {
            return Task.Run(() =>
            {
                using var audio = new NAudio.CoreAudioApi.MMDeviceEnumerator();
                var outputs = audio.EnumerateAudioEndPoints(NAudio.CoreAudioApi.DataFlow.Render, NAudio.CoreAudioApi.DeviceState.Active);
                var inputs = audio.EnumerateAudioEndPoints(NAudio.CoreAudioApi.DataFlow.Capture, NAudio.CoreAudioApi.DeviceState.Active);
                using var routing = new AppAudioRouting();
                _ = routing.GetOutput((uint)Environment.ProcessId);
                var discord = DiscordCallAudio.ReadOutputs("Discord");
                bool? muted = DiscordMicrophone.ReadMuted("Discord");
                Console.WriteLine($"Windows audio: {outputs.Count} outputs, {inputs.Count} inputs. Discord routing={discord.CanRoute}, render session={discord.Devices.Any(d => d.InUse)}, Discord microphone muted={muted?.ToString() ?? "unavailable"}.");
                if (args.Contains("--test-output"))
                {
                    uint pid = (uint)Environment.ProcessId;
                    string? previous = routing.GetOutput(pid);
                    using var output = outputs[0];
                    try
                    {
                        routing.SetOutput(pid, output.ID);
                        Check(string.Equals(output.ID, routing.GetOutput(pid), StringComparison.OrdinalIgnoreCase),
                            "Windows returns the output set for the test process");
                    }
                    finally { routing.SetOutput(pid, previous); }
                    Check(routing.GetOutput(pid) == previous, "The test process output preference is restored");
                }
                return 0;
            }).GetAwaiter().GetResult();
        }
        string voicePath = System.IO.Path.GetTempFileName();
        try
        {
            var started = new DateTimeOffset(new DateTime(2026, 11, 20, 14, 0, 0, DateTimeKind.Local));
            var log = new DiscordCallMonitor.VoiceLog(started);
            string Event(int seconds, string id, string kind, string message) =>
                $"[{started.AddSeconds(seconds):yyyy-MM-dd HH:mm:ss.fff}] [info]  [RTCConnection({id}, {kind})] {message}";
            void Append(string line) => System.IO.File.AppendAllText(voicePath, line + "\r\n");

            Append(Event(-60, "previous", "default", "RTC connection state: RTC_CONNECTING => RTC_CONNECTED"));
            Append(Event(1, "share", "stream", "RTC connection state: RTC_CONNECTING => RTC_CONNECTED"));
            log.Refresh(voicePath);
            Check(!log.CallStarted.HasValue, "Old client events and screen shares alone do not mark a Discord call");

            System.IO.File.AppendAllText(voicePath, Event(2, "voice", "default", "RTC connection state: RTC_CONNECTING => RTC_CONNECTED"));
            log.Refresh(voicePath);
            Check(!log.CallStarted.HasValue, "Discord log reading waits for a complete line");
            Append("");
            log.Refresh(voicePath);
            Check(log.CallStarted == started.AddSeconds(2), "A Discord call can be detected without a window title or audio capture");

            Append(Event(3, "voice", "default", "RTC connection state: RTC_CONNECTED => RTC_CONNECTED"));
            Append(Event(4, "share", "stream", "Destroy RTCConnection"));
            log.Refresh(voicePath);
            Check(log.CallStarted == started.AddSeconds(2), "Duplicate events and closing a share preserve the call timer");

            Append(Event(5, "next", "default", "RTC connection state: RTC_CONNECTING => RTC_CONNECTED"));
            Append(Event(6, "voice", "default", "Destroy RTCConnection"));
            log.Refresh(voicePath);
            Check(log.CallStarted == started.AddSeconds(5), "A delayed disconnect cannot close a different voice connection");
            Append(Event(7, "next", "default", "RTC connection state: RTC_CONNECTED => RTC_DISCONNECTED"));
            log.Refresh(voicePath);
            Check(!log.CallStarted.HasValue, "Disconnect clears the detected call");

            Append(Event(8, "new", "default", "RTC connection state: RTC_CONNECTING => RTC_CONNECTED"));
            log.Refresh(voicePath);
            System.IO.File.WriteAllText(voicePath, "");
            log.Refresh(voicePath);
            Check(!log.CallStarted.HasValue, "Truncating the Discord log clears obsolete calls");
        }
        finally { System.IO.File.Delete(voicePath); }
        if (args.Contains("--control-center"))
        {
            var connectivity = Task.Run(WindowsConnectivity.ReadAsync).GetAwaiter().GetResult();
            Check(connectivity.Vpn.Available, "Windows can enumerate native VPN connections");
            Console.WriteLine($"PASS: read-only Windows status. Wi-Fi={connectivity.Wifi}, Bluetooth={connectivity.Bluetooth}, airplane={connectivity.Airplane}, VPN connected={connectivity.Vpn.Name != null}, Windows proxy={connectivity.Vpn.ProxyConfigured}.");
            return 0;
        }
        Check(WindowsConnectivity.IsVpnAdapter("WireGuard Tunnel") && WindowsConnectivity.IsVpnAdapter("Fortinet SSL VPN Virtual Ethernet Adapter")
            && WindowsConnectivity.IsVpnAdapter("OpenVPN Data Channel Offload") && WindowsConnectivity.IsVpnAdapter("Wintun Userspace Tunnel")
            && !WindowsConnectivity.IsVpnAdapter("WAN Miniport (IP)") && !WindowsConnectivity.IsVpnAdapter("Hyper-V Virtual Ethernet Adapter"),
            "VPN matching detects third-party tunnel drivers without marking WAN miniports or virtualization adapters as connected");
        Check(WindowsConnectivity.IsVpnAddress(System.Net.IPAddress.Parse("10.5.0.2"))
            && WindowsConnectivity.IsVpnAddress(System.Net.IPAddress.Parse("fd00::2"))
            && !WindowsConnectivity.IsVpnAddress(System.Net.IPAddress.Parse("169.254.7.5"))
            && !WindowsConnectivity.IsVpnAddress(System.Net.IPAddress.Parse("fe80::2"))
            && !WindowsConnectivity.IsVpnAddress(System.Net.IPAddress.Loopback),
            "A tunnel requires a configured address, including IPv6-only VPNs");
        var calculator = new WidgetCalculator();
        foreach (string key in new[] { "1", "2", "×", "3", "=", "÷", "4", "=" }) calculator.Press(key);
        Check(calculator.Display == "9", "Widget calculator evaluates chained operations");
        foreach (string key in new[] { "÷", "0", "=" }) calculator.Press(key);
        Check(calculator.HasError, "Widget calculator reports division by zero");
        foreach (string key in new[] { "5", "±", "⌫" }) calculator.Press(key);
        Check(!calculator.HasError && calculator.Display == "0", "Widget calculator recovers and removes the last signed digit");
        var clock = new ManualTime();
        var timer = new DashboardTimer(clock);
        timer.SetMinutes(1);
        timer.Toggle();
        clock.Advance(15);
        timer.Toggle();
        clock.Advance(100);
        Check(timer.Paused && timer.Display == "00:45", "Countdown keeps remaining time while paused");
        timer.Toggle();
        clock.Advance(45);
        Check(timer.Tick() && !timer.Tick() && !timer.Paused && timer.Display == "00:00", "Countdown completes once");
        timer.Toggle();
        Check(timer.Running && timer.Display == "01:00", "Countdown restarts with its original duration");
        timer.Select(DashboardTimer.Mode.Stopwatch);
        timer.Toggle();
        clock.Advance(62);
        Check(timer.Display == "01:02" && !timer.Tick(), "Stopwatch counts up without completing");
        timer.Reset();
        Check(timer.Display == "00:00" && !timer.Running, "Reset stops and clears stopwatch");
        timer.Select(DashboardTimer.Mode.Pomodoro);
        timer.Toggle();
        for (int round = 1; round <= 4; round++)
        {
            clock.Advance(25 * 60);
            Check(timer.Tick() && timer.Break && timer.Round == round
                && timer.Display == (round == 4 ? "15:00" : "05:00"), "Pomodoro alternates work and breaks, with a long fourth break");
            clock.Advance((round == 4 ? 15 : 5) * 60);
            Check(timer.Tick() && !timer.Break && timer.Round == round % 4 + 1, "Pomodoro starts the next work interval");
        }
        var now = new DateTimeOffset(new DateTime(2026, 11, 20, 10, 0, 0, DateTimeKind.Local));
        Check(ReminderTime.Parse("через 20 мин", now) == now.AddMinutes(20), "Relative reminder respects the current time");
        Check(ReminderTime.Parse("18:30", now)?.DateTime == now.Date.AddHours(18.5), "Future time resolves to today");
        Check(ReminderTime.Parse("завтра 9:00", now)?.DateTime == now.Date.AddDays(1).AddHours(9), "Tomorrow resolves to the next date");
        Check(ReminderTime.Parse("15.11 14:00", now)?.DateTime == new DateTime(2027, 11, 15, 14, 0, 0), "A past calendar date rolls over to its next occurrence");
        Check(ReminderTime.Parse("31.02 14:00", now) == null && ReminderTime.Parse("25:61", now) == null, "Invalid dates and times are rejected");
        var agentConfig = System.Text.Json.Nodes.JsonNode.Parse("""{"hooks":{"Stop":[{"hooks":[{"type":"command","command":"existing"}]}],"Other":[]}}""")!.AsObject();
        string before = agentConfig.ToJsonString();
        string hook = AiAgentHooks.Command(AiAgentHooks.Agent.Codex);
        Check(AiAgentHooks.UpdateConfig(agentConfig, hook) && agentConfig["hooks"]!["Stop"]!.AsArray().Count == 2, "Agent setup appends an independent Stop hook");
        Check(!AiAgentHooks.UpdateConfig(agentConfig, hook) && agentConfig.ToJsonString() == before, "Disconnect preserves the user's existing hooks");
        var timedLyrics = LyricsService.Parse("[offset:-500]\r\n[00:01.00][00:03.500]First\r\n[00:05.20]Second\r\n[00:08.00]\r\n[00:99.10]Invalid");
        Check(timedLyrics.Length == 4 && LyricsService.LineAt(timedLyrics, .49) == "" && LyricsService.LineAt(timedLyrics, .5) == "First",
            "LRC supports offsets, repeated timestamps and CRLF");
        Check(LyricsService.LineAt(timedLyrics, 4.7) == "Second" && LyricsService.LineAt(timedLyrics, 7.5) == ""
            && LyricsService.LineAt(timedLyrics, 3) == "First", "LRC handles seeks and instrumental breaks");
        var lookup = LyricsService.LookupUri(new("A & B", "Artist", "private-player-id"), "", 0);
        Check(lookup.Host == "lrclib.net" && lookup.Query.Contains("track_name=A%20%26%20B") && !lookup.Query.Contains("private-player-id")
            && !lookup.Query.Contains("duration"), "Lyrics lookup only sends encoded media metadata and skips unavailable duration");
        using (var client = new System.Net.Http.HttpClient(new LyricsResponseHandler()))
        {
            var found = LyricsService.FindAsync(client, new("Track", "Artist", ""), "", 180, CancellationToken.None).GetAwaiter().GetResult();
            Check(found.Lines.Length == 1 && found.Lines[0].Text == "Synced line", "LRCLIB lookup reads the synchronized response");
        }
        using (var client = new System.Net.Http.HttpClient(new LyricsResponseHandler(search: true)))
        {
            var track = new LyricsService.Track("Много дыма (Official Video)", "FED ELMID", "");
            var matched = LyricsService.FindAsync(client, track, "", 180, CancellationToken.None).GetAwaiter().GetResult();
            Check(matched.Lines.Single().Text == "Matched line", "Lyrics search normalizes titles and matches artists before ranking by duration");
            var plain = LyricsService.FindAsync(client, track, "", 230, CancellationToken.None).GetAwaiter().GetResult();
            Check(plain.Lines.Length == 0 && plain.Plain == "Matched lyrics", "A different track duration falls back to plain text");
        }
        if (args.Contains("--volume-events")) return CheckVolumeEvents();
        if (args.Contains("--probe-desktop-fps"))
        {
            var desktop = new DesktopCompositionFps();
            desktop.Poll();
            Thread.Sleep(1100);
            desktop.Poll();
            Check(desktop.Rate is >= 0, "Windows DWM supplies valid composition timings in the current desktop session");
            Console.WriteLine($"PASS: DWM desktop composition: {desktop.Rate:0.0} FPS, without screen capture.");
            return 0;
        }
        if (args.Contains("--verify-release")) return CheckPublishedRelease();
        if (args is ["--fps-trace", var path, var expectedPid, var expectedSource, var minimumFrames])
        {
            using var trace = new ETWTraceEventSource(path);
            int targetPid = int.Parse(expectedPid);
            var counts = new long[(int)FpsService.PresentKind.KernelPresent + 1];
            trace.AllEvents += data =>
            {
                if (data.ProcessID == targetPid) counts[(int)FpsService.ClassifyPresent(data)]++;
            };
            trace.Process();
            var source = counts[1] > 0 ? "runtime" : (counts[2] > 0 || counts[3] > 0) ? "history" : "present";
            long frames = FpsService.SelectFrameCount(counts[1], counts[2], counts[3], counts[4]);
            string result = $"PID {targetPid}: {frames} {source} frames (runtime={counts[1]}, history={counts[2]}, detailed={counts[3]}, present={counts[4]})";
            Check(source == expectedSource && frames >= long.Parse(minimumFrames), result);
            Console.WriteLine($"PASS: {result} from ETL.");
            return 0;
        }
        if (args.Contains("--probe-screenshot"))
        {
            var (frame, bounds) = ScreenCaptureService.CaptureDesktopAsync().GetAwaiter().GetResult();
            Check(frame.IsFrozen && frame.PixelWidth == bounds.Width && frame.PixelHeight == bounds.Height, "Desktop capture returns a full-resolution transferable bitmap");
            var monitor = ScreenCaptureService.CaptureMonitorAsync(IntPtr.Zero).GetAwaiter().GetResult();
            Check(monitor.IsFrozen && monitor.PixelWidth > 0 && monitor.PixelHeight > 0, "Primary monitor capture works without Snipping Tool");
            Console.WriteLine($"PASS: desktop {frame.PixelWidth}x{frame.PixelHeight}; monitor {monitor.PixelWidth}x{monitor.PixelHeight}; no files or clipboard data written.");
            return 0;
        }
        var captureDesktop = new System.Drawing.Rectangle(-1920, -1080, 5760, 3240);
        Check(ScreenCaptureService.SelectionBounds(new(-1800, -900), new(200, 500), captureDesktop) == new System.Drawing.Rectangle(-1800, -900, 2000, 1400), "Capture selection supports negative coordinates and spans monitors");
        Check(ScreenCaptureService.SelectionBounds(new(200, 500), new(-1800, -900), captureDesktop) == new System.Drawing.Rectangle(-1800, -900, 2000, 1400), "Capture selection works when dragged up and left");
        Check(ScreenCaptureService.SelectionBounds(new(-2500, -2000), new(5000, 4000), captureDesktop) == captureDesktop, "Capture selection clamps at virtual desktop edges");
        Check(ScreenCaptureService.SelectionBounds(new(500, 500), new(500, 500), captureDesktop).Size == System.Drawing.Size.Empty, "A click cannot save an empty capture");
        Check(!GitHubUpdateService.IsNewerVersion(new Version(1, 1, 7), new Version(1, 1, 7, 0)), "The current release is not offered again when its tag omits a zero revision");
        Check(GitHubUpdateService.IsNewerVersion(new Version(1, 1, 8), new Version(1, 1, 7, 0)), "A newer Windows build is offered");
        Check(!GitHubUpdateService.IsNewerVersion(new Version(1, 1, 6), new Version(1, 1, 7, 0)), "An older release cannot be installed as an update");
        Check(CpuTemperatureService.SelectCelsius([("CPU Package", 72f), ("CPU Core #1", 81f)]) == 72, "CPU package temperature takes priority over individual cores");
        Check(CpuTemperatureService.SelectCelsius([("CPU Core #1", 61f), ("CPU Core #2", 78f)]) == 78, "Hottest core used when package sensor is absent");
        Check(CpuTemperatureService.SelectCelsius([("CPU Core #1", 41f), ("Distance to TjMax Core #1", 59f)]) == 41, "Distance from the thermal limit is never treated as the CPU temperature");
        Check(CpuTemperatureService.SelectCelsius([("CPU Package", null), ("CPU Core #1", float.NaN), ("CPU Core #2", 200f)]) == -1, "Unavailable and invalid CPU sensors remain unavailable");
        FpsService.ParseSample("144.20|72", out var measuredFps, out int measuredTemperature);
        Check(measuredFps == 144.2 && measuredTemperature == 72, "Elevated helper delivers FPS and real CPU temperature");
        var desktopFps = new DesktopCompositionFps();
        long second = System.Diagnostics.Stopwatch.Frequency;
        desktopFps.Sample(100, second);
        Check(desktopFps.Rate == null, "Desktop FPS needs two actual composition samples");
        desktopFps.Sample(220, 3 * second);
        Check(desktopFps.Rate == 60, "Desktop FPS uses measured frames and elapsed time");
        desktopFps.Sample(220, 4 * second);
        Check(desktopFps.Rate == 0, "Idle desktop reports zero new frames without substituting monitor refresh rate");
        desktopFps.Sample(1, 5 * second);
        Check(desktopFps.Rate == null, "A compositor reset never creates a bogus FPS spike");
        desktopFps.Sample(null, 6 * second);
        desktopFps.Sample(900, 7 * second);
        Check(desktopFps.Rate == null, "Samples on opposite sides of a DWM failure are not compared");
        desktopFps.Reset();
        desktopFps.Sample(920, 8 * second);
        Check(desktopFps.Rate == null, "Re-enabling game mode starts a fresh desktop FPS measurement");
        FpsService.ParseSample("0.00|-1", out measuredFps, out measuredTemperature);
        Check(measuredFps == 0 && measuredTemperature == -1, "Zero rendered frames differ from unavailable sensor");
        FpsService.ParseSample("NaN|999", out measuredFps, out measuredTemperature);
        Check(measuredFps == null && measuredTemperature == -1, "Malformed helper values rejected");
        FpsService.ParseSample("-|62", out measuredFps, out measuredTemperature);
        Check(measuredFps == null && measuredTemperature == 62, "Temperature remains readable when DirectX tracing is unavailable");
        var pipeName = "DynamicIsland.Features." + Guid.NewGuid().ToString("N");
        using (var identity = WindowsIdentity.GetCurrent())
        using (var pipe = FpsService.CreateServerPipe(pipeName))
        using (var client = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous, TokenImpersonationLevel.Identification))
        {
            var permissions = pipe.GetAccessControl();
            var rules = permissions.GetAccessRules(true, true, typeof(SecurityIdentifier));
            var user = identity.User!;
            Check(user.Equals(permissions.GetOwner(typeof(SecurityIdentifier))) && rules.Count == 1
                && rules[0] is PipeAccessRule { AccessControlType: AccessControlType.Allow } rule && user.Equals(rule.IdentityReference),
                "Helper pipe is restricted to the actual account SID, not the token's default owner");
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var connected = pipe.WaitForConnectionAsync(timeout.Token);
            client.ConnectAsync(2000, timeout.Token).GetAwaiter().GetResult();
            connected.GetAwaiter().GetResult();
            var buffer = new byte[1];
            var reading = pipe.ReadAsync(buffer.AsMemory(), timeout.Token).AsTask();
            client.WriteAsync(new byte[] { 37 }.AsMemory(), timeout.Token).AsTask().GetAwaiter().GetResult();
            Check(reading.GetAwaiter().GetResult() == 1 && buffer[0] == 37, "Account-scoped pipe supports the identification-only client");
        }
        var theme = new UserTheme("Морская волна 🌊", "#123456", "#234567", "#AbCdEf", false);
        Check(ThemeCode.Import(ThemeCode.Export(theme)) == theme, "Theme travels without loss of Unicode or colors");
        foreach (string bad in new[] { "", "DI2:AAAA", "DI1:***", "DI1:" + Convert.ToBase64String("{}"u8.ToArray()), new string('a', 3000) })
        { try { ThemeCode.Import(bad); throw new Exception("Invalid theme accepted"); } catch (FormatException) { checks++; } }
        Check(!ThemeCode.Valid(theme with { Accent = "red" }), "Imported colors must be explicit RGB");
        string calendar = "BEGIN:VCALENDAR\r\nVERSION:2.0\r\nPRODID:-//Island tests//EN\r\nBEGIN:VEVENT\r\nUID:test-recurring\r\nDTSTART;TZID=Europe/Moscow:20261115T120000\r\nDTEND;TZID=Europe/Moscow:20261115T123000\r\nRRULE:FREQ=DAILY;COUNT=4\r\nEXDATE;TZID=Europe/Moscow:20261116T120000\r\nSUMMARY:Test meeting\r\nDESCRIPTION:Join https://meet.google.com/abc-defg-hij\r\nEND:VEVENT\r\nEND:VCALENDAR\r\n";
        var meetings = CalendarReader.Read(calendar, DateTimeOffset.Parse("2026-11-15T08:00:00Z"));
        Check(meetings.Count == 3, "Calendar recurrence excludes EXDATE");
        Check(meetings[0].Start == DateTimeOffset.Parse("2026-11-15T09:00:00Z"), "Calendar honors Moscow timezone");
        Check(meetings[0].Join?.Host == "meet.google.com", "Meeting link extracted");
        Check(CalendarReader.FindCall("https://zoom.us.attacker.example/j/123") == null, "Call URL lookalike rejected");
        Check(CalendarReader.FindCall("https://name@zoom.us/j/123") == null, "Call URL userinfo rejected");
        Check(CalendarReader.FindCall("https://us02web.zoom.us/j/123") != null, "Legitimate Zoom regional host accepted");
        Check(CalendarReader.Read(calendar, DateTimeOffset.Parse("2026-12-30T00:00:00Z")).Count == 0, "Expired meetings omitted");
        Check(WindowSignals.Progress("Copying (42%)") == 42 && WindowSignals.Progress("archive — 100 %") == 100, "Window job progress");
        Check(WindowSignals.Progress("101%") == null && WindowSignals.Progress("no progress") == null, "Invalid job percentage rejected");
        Check(WindowSignals.UnreadCount("(12) Telegram") == 12 && WindowSignals.UnreadCount("exDesktop [3]") == 3 && WindowSignals.UnreadCount("Telegram 2026") == 0, "Unread counter avoids ordinary numbers");
        Check(WindowSignals.UnreadCount("\u200eTelegram – (42)") == 42 && WindowSignals.UnreadCount("\u200e(7) Telegram") == 7, "Telegram trailing counts and direction markers supported");
        foreach (string bad in new[] { "cmd.exe", "file:///C:/Windows", "javascript:alert(1)", "https://localhost/", "https://127.0.0.1/", "https://user:secret@example.com/", "steam://install/123" })
            Check(VoiceLauncher.Resolve(bad) == null, "Voice launch rejects shell, local, credentialed or unknown protocol targets");
        Check(VoiceLauncher.Resolve("telegram") == "tg://" && VoiceLauncher.Resolve("https://example.com/path") != null, "Voice opens supported targets");
        Check(FpsService.IsPresent(new("CA11C036-0102-4A2D-A6AD-F03CFED5D3C9"), 42) && !FpsService.IsPresent(new("CA11C036-0102-4A2D-A6AD-F03CFED5D3C9"), 43), "FPS counts starts, not both start and stop");
        Check(FpsService.SelectFrameCount(60, 60, 61, 62) == 60 && FpsService.SelectFrameCount(0, 60, 70, 50) == 70
            && FpsService.SelectFrameCount(0, 0, 0, 50) == 50 && FpsService.SelectFrameCount(0, 0, 0, 0) == 0, "FPS falls back to one kernel source without adding overlapping frame counts");
        FpsService.ParseSample("?|72", out var startingFps, out int startingTemperature);
        Check(startingFps == null && startingTemperature == 72, "CPU samples are available before ETW finishes starting");
        string releaseJson = "{\"tag_name\":\"v1.2.0\",\"name\":\"1.2\",\"assets\":[{\"name\":\"Setup.exe\",\"browser_download_url\":\"https://github.com/example/island/releases/download/v1.2.0/Setup.exe\"},{\"name\":\"SHA256SUMS.txt\",\"browser_download_url\":\"https://github.com/example/island/releases/download/v1.2.0/SHA256SUMS.txt\"}]}";
        try { GitHubUpdateService.Parse(releaseJson); throw new Exception("A different GitHub repository was accepted"); }
        catch (FormatException) { checks++; }
        releaseJson = releaseJson.Replace("example/island", GitHubUpdateService.RepositoryName, StringComparison.Ordinal);
        Check(GitHubUpdateService.Parse(releaseJson).Version == new Version(1, 2, 0), "Update resolves the installer in the official release");
        string brandedRelease = releaseJson.Replace("Setup.exe", "ocdynamicisland.exe");
        Check(GitHubUpdateService.Parse(brandedRelease).InstallerName == "ocdynamicisland.exe", "Branded installer is supported");
        string bothInstallers = releaseJson.Replace("\"assets\":[", "\"assets\":[{\"name\":\"ocdynamicisland.exe\",\"browser_download_url\":\"https://github.com/" + GitHubUpdateService.RepositoryName + "/releases/download/v1.2.0/ocdynamicisland.exe\"},");
        Check(GitHubUpdateService.Parse(bothInstallers).InstallerName == "ocdynamicisland.exe", "Branded installer takes priority over legacy Setup.exe");
        try { GitHubUpdateService.Parse(brandedRelease.Replace("https://github.com/", "https://outside.example/")); throw new Exception("External installer accepted"); }
        catch (FormatException) { checks++; }
        foreach (string bad in new[] { releaseJson.Replace("SHA256SUMS.txt", "other.txt"), releaseJson.Replace("/download/v1.2.0/", "/download/v1.2.1/") })
        { try { GitHubUpdateService.Parse(bad); throw new Exception("Unsafe release accepted"); } catch (FormatException) { checks++; } }
        string digest = new string('a', 64);
        Check(GitHubUpdateService.Digest(digest + "  Setup.exe", "Setup.exe") == digest, "Mandatory exact-file checksum read");
        foreach (string bad in new[] { "", digest + "  another.exe", digest + "  Setup.exe\n" + digest + "  Setup.exe" })
        { try { GitHubUpdateService.Digest(bad, "Setup.exe"); throw new Exception("Missing or ambiguous digest accepted"); } catch (FormatException) { checks++; } }
        var migrated = JsonSerializer.Deserialize<MainWindow.AppSettings>("{\"NotificationDurationSeconds\":7,\"SelectedTheme\":\"Ocean\"}")!;
        Check(migrated.CompactWidth == 210 && migrated.NotificationDurationSeconds == 7 && migrated.SelectedTheme == "Ocean" && !migrated.FollowCursorMonitor, "Settings migration preserves values and safe defaults");
        var legacyRepository = JsonSerializer.Deserialize<MainWindow.AppSettings>("{\"UpdateRepository\":\"example/custom\"}");
        Check(legacyRepository != null && !JsonSerializer.Serialize(legacyRepository).Contains("UpdateRepository")
            && GitHubUpdateService.ReleasesPage.ToString() == "https://github.com/poweredoutside/dynamic-island-for-windows/releases",
            "Legacy update settings cannot override the official repository");
        Check(migrated.AutoCheckUpdates && migrated.Language == "system" && migrated.GeminiSpeechLanguage == "auto",
            "System UI language, automatic update checks and automatic Live language default on for missing settings");
        Check(JsonSerializer.Deserialize<MainWindow.AppSettings>("{\"Language\":\"Deutsch\",\"AutoCheckUpdates\":false}") is { Language: "Deutsch", AutoCheckUpdates: false }, "Manual language and update preferences survive migration");
        Check(MainWindow.LanguageForCulture("ru-RU") == "Русский" && MainWindow.LanguageForCulture("es-MX") == "Español"
            && MainWindow.LanguageForCulture("ja-JP") == "English", "Windows UI locales match the supported base language or fall back to English");
        var secondary = new System.Drawing.Rectangle(-1920, -240, 1920, 1080);
        Check(MainWindow.IslandWindowLeft(secondary, 1360, 100, 1.5, true) == -1640, "Docked island ignores floating offsets on a secondary monitor");
        Check(MainWindow.IslandWindowLeft(secondary, 1360, 100, 1.5, false) == -1490, "Floating island offsets are restored in monitor pixels");
        var due = DateTimeOffset.Now.AddMinutes(12);
        migrated.Timers.Add(new(Guid.NewGuid(), "Test", due));
        Check(JsonSerializer.Deserialize<MainWindow.AppSettings>(JsonSerializer.Serialize(migrated))!.Timers.Single().Due == due, "Timer deadlines survive serialization");

        using (var audio = new DesktopAudioService())
        {
            try { var master = audio.Master(); var apps = audio.Apps(); Check(master.Volume is >= 0 and <= 1 && apps.All(a => a.Volume is >= 0 and <= 1), "Read-only CoreAudio runtime probe"); Console.WriteLine($"Audio available; session count={apps.Count}"); }
            catch (System.Runtime.InteropServices.COMException) { Console.WriteLine("Audio device unavailable; UI handles this case."); }
        }
        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        var window = new MainWindow();
        Check(window.Title == "OC - Dynamic Island", "Product window uses the new display name");
        Check(typeof(MainWindow).Assembly.GetCustomAttribute<AssemblyProductAttribute>()?.Product == "OC - Dynamic Island", "Windows file metadata uses the new product name");
        const BindingFlags flags = BindingFlags.NonPublic | BindingFlags.Instance;
        object? Call(string name, params object?[] values) => typeof(MainWindow).GetMethod(name, flags)!.Invoke(window, values);
        T Element<T>(string name) => (T)window.FindName(name);
        var settings = (MainWindow.AppSettings)typeof(MainWindow).GetField("_settings", flags)!.GetValue(window)!;
        settings.Language = "English";
        Check((JsonSerializer.Deserialize<MainWindow.AppSettings>("{\"LevelHud\":false}")! is { VolumeIslandHud: null, LevelHud: false }), "Migration retains a previously disabled HUD");
        settings.VolumeIslandHud = true;
        for (int i = 0; i < 1000; i++) Call("VolumeChanged", new VolumeIslandService.Snapshot(i / 999f, i == 999));
        Check((bool)typeof(MainWindow).GetField("_volumeDispatchPending", flags)!.GetValue(window)!, "Rapid changes schedule a single UI delivery");
        var drain = new DispatcherFrame(); Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() => drain.Continue = false)); Dispatcher.PushFrame(drain);
        Check(Element<TextBlock>("LevelHudText").Text == "Muted", "Latest mute-only snapshot wins in the selected language, without a system scan");
        Call("SetVolumeIslandHud", false); Call("VolumeChanged", new VolumeIslandService.Snapshot(.5f, false));
        drain = new DispatcherFrame(); Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() => drain.Continue = false)); Dispatcher.PushFrame(drain);
        Check(Element<Border>("LevelHudBorder").Visibility == Visibility.Collapsed, "Disabled HUD ignores already queued callbacks");
        Check((bool)typeof(MainWindow).GetMethod("IsInteractiveIslandChild", BindingFlags.Static | BindingFlags.NonPublic)!.Invoke(null, [Element<System.Windows.Controls.Button>("BtnQuickDnd")])!, "Action buttons are excluded from body drag capture");
        Check((bool)typeof(MainWindow).GetMethod("IsInteractiveIslandChild", BindingFlags.Static | BindingFlags.NonPublic)!.Invoke(null, [Element<Border>("CompactProgressPanel")])!, "Progress panels keep their own click target");
        var islandBody = Element<Border>("IslandBorder");
        var hoverTimer = (DispatcherTimer)typeof(MainWindow).GetField("_hoverDelay", flags)!.GetValue(window)!;
        hoverTimer.Start();
        Call("BeginBodyGesture", new Point(100, 20));
        Check((bool)typeof(MainWindow).GetField("_isClickCandidate", flags)!.GetValue(window)!, "Body press stays a click candidate");
        Check(!hoverTimer.IsEnabled, "Press cancels pending hover morphology");
        var up = new System.Windows.Input.MouseButtonEventArgs(System.Windows.Input.Mouse.PrimaryDevice, 1, System.Windows.Input.MouseButton.Left)
            { RoutedEvent = UIElement.MouseLeftButtonUpEvent, Source = islandBody };
        Call("IslandBorder_MouseLeftButtonUp", islandBody, up);
        Check(typeof(MainWindow).GetField("_currentState", flags)!.GetValue(window)!.ToString() == "Expanded", "Matching release expands the island");
        Check(!(bool)typeof(MainWindow).GetField("_isClickCandidate", flags)!.GetValue(window)!, "Release clears the gesture before changing geometry");
        // Unloaded product window: no integrations, microphone, UAC, settings saves or messages.
        settings.CustomThemes.Add(theme); Call("LoadFeatureThemes");
        settings.SelectedTheme = "User: " + theme.Name; Call("ApplyCurrentSettingsToUi");
        Check(settings.SelectedTheme == "User: " + theme.Name, "Custom theme restored before UI initialization");
        var root = (FrameworkElement)window.Content;
        string directory = System.IO.Path.GetFullPath(args.FirstOrDefault() ?? "artifacts/feature-checks-1.1.5"); System.IO.Directory.CreateDirectory(directory);
        void Render(string name, bool settingsPage)
        {
            var island = Element<Border>("IslandBorder"); island.Width = 740; island.Height = 540; island.RenderTransform = Transform.Identity;
            var view = Element<FrameworkElement>(settingsPage ? "SettingsView" : "DashboardSectionView");
            view.BeginAnimation(UIElement.OpacityProperty, null); view.Opacity = 1;
            if (settingsPage)
            {
                var section = Element<FrameworkElement>("SettingsFeatureScroll");
                section.BeginAnimation(UIElement.OpacityProperty, null); section.Opacity = 1;
            }
            root.Measure(new Size(1360, 700)); root.Arrange(new Rect(0, 0, 1360, 700)); root.UpdateLayout();
            var visual = new DrawingVisual(); using (var drawing = visual.RenderOpen()) drawing.DrawRectangle(new VisualBrush(island), null, new Rect(0, 0, 740, 540));
            var bitmap = new RenderTargetBitmap(740, 540, 96, 96, PixelFormats.Pbgra32); bitmap.Render(visual);
            var encoder = new PngBitmapEncoder(); encoder.Frames.Add(BitmapFrame.Create(bitmap)); using var file = System.IO.File.Create(System.IO.Path.Combine(directory, name + ".png")); encoder.Save(file);
            double contentWidth = Element<StackPanel>(settingsPage ? "SettingsFeatureContent" : "DashboardSectionContent").ActualWidth;
            Check(contentWidth > 400 && contentWidth <= (settingsPage ? 542 : 700), name + " content fits the viewport");
        }
        foreach (string palette in new[] { "Midnight", "Snow" })
        {
            var themes = (List<MainWindow.ThemePreset>)typeof(MainWindow).GetField("_themes", flags)!.GetValue(window)!;
            settings.SelectedTheme = palette; Call("ApplyTheme", themes.Single(t => t.Key == palette));
            var frame = new DispatcherFrame(); var settle = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(300) };
            settle.Tick += (_, _) => { settle.Stop(); frame.Continue = false; }; settle.Start(); Dispatcher.PushFrame(frame);
            foreach (string page in new[] { "layout", "themes", "calendar", "timers", "music", "chat", "diagnostics", "updates", "welcome" })
            {
                bool settingsPage = page is "layout" or "themes" or "diagnostics" or "updates";
                Call(settingsPage ? "OpenSettingsFeaturePage" : "OpenFeaturePage", page);
                Render(palette + "-" + page, settingsPage);
            }
        }
        settings.CompactWidth = 300; settings.CompactHeight = 70; settings.CornerRounding = 0;
        Call("ApplyFeatureAppearance"); Call("UpdateIdleContent");
        Check(settings.CompactWidth == 300, "Custom dimensions retained");
        Call("BuildCharactersGrid");
        Check(Element<System.Windows.Controls.Primitives.UniformGrid>("CharactersUniformGrid").Children.Count == 44, "Original mascots plus 22 and None");
        foreach (string character in new[] { "Puppy", "Fox", "Panda", "Bear", "Frog", "Penguin", "Chick", "Piggy", "Koala", "Mouse", "Bee", "Octopus", "Mushroom", "Cactus", "Alien", "Bat", "Moon", "Sun", "Flame", "Droplet", "Heart", "Pumpkin" })
        {
            var view = (Viewbox)Call("CreateCharacterVector", character, 36d)!;
            Check(((Canvas)view.Child).Children.Count >= 2, character + " has drawn body and animated eyes");
        }
        // A reminder cannot hijack the click of a currently visible messenger toast.
        var noticeType = typeof(MainWindow).GetNestedType("IslandNotification", BindingFlags.NonPublic)!;
        var notice = Activator.CreateInstance(noticeType, 123u, "Synthetic notification", true, "test.source", "test", null, DateTimeOffset.Now, Task.FromResult<NotificationActivationService.Target?>(null));
        typeof(MainWindow).GetField("_visibleNotification", flags)!.SetValue(window, notice);
        Call("FeatureNotice", "Synthetic reminder", new Action(() => { }));
        Check(typeof(MainWindow).GetField("_featureNoticeAction", flags)!.GetValue(window) == null, "Feature reminder never replaces messenger click target");
        Call("DisposeFeatures"); app.Shutdown();
        Console.WriteLine($"PASS: {checks} feature checks; offscreen previews: {directory}"); return 0;
    }

    private static int CheckAppMixer()
    {
        using var devices = new MMDeviceEnumerator();
        using var defaultOutput = devices.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
        string? alternateId = null;
        foreach (var device in devices.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active))
            using (device)
                if (device.ID != defaultOutput.ID) alternateId ??= device.ID;
        string targetId = defaultOutput.ID;
        using var secondary = alternateId == null ? null : devices.GetDevice(alternateId);
        using var targetPlayback = StartSilence(defaultOutput);
        using var secondaryPlayback = secondary == null ? null : StartSilence(secondary);
        using var mixer = new DesktopAudioService();

        DesktopAudioService.AppVolume? target = null;
        if (!SpinWait.SpinUntil(() => (target = FindSession(targetId)) != null, 3000) || target == null)
            throw new InvalidOperationException("The mixer must list live sessions on the default endpoint.");
        if (mixer.Apps().Any(session => session.EndpointId != targetId))
            throw new InvalidOperationException("The mixer must follow the default playback endpoint.");
        var master = mixer.Master();

        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        var window = new MainWindow();
        var panel = new StackPanel();
        var (_, refreshRow) = ((StackPanel, Action<DesktopAudioService.AppVolume, long>))typeof(MainWindow)
            .GetMethod("AddAppMixerRow", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(window, [panel, target])!;
        var row = (StackPanel)panel.Children[0];
        var slider = row.Children.OfType<Slider>().Single();
        var mute = row.Children.OfType<Button>().Single();
        var sliderVolume = target.Volume > .5f ? 35 : 75;
        try
        {
            mixer.SetApp(target, 0, true);
            if (mixer.SetApp(target, sliderVolume / 100f, null) is not { Muted: true })
                throw new InvalidOperationException("The slider must preserve a session's explicit mute.");
            mixer.SetApp(target, null, false);
            refreshRow(FindSession(targetId)!, Stopwatch.GetTimestamp());
            slider.Value = sliderVolume + 1;
            mute.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            if (FindSession(targetId) is not { } actual || Math.Abs(actual.Volume - slider.Value / 100) > .001
                || !actual.Muted)
                throw new InvalidOperationException("The mixer row must change volume and mute on its own endpoint.");
            if (mixer.Master() != master)
                throw new InvalidOperationException("The mixer row changed the app on the other output or Windows master volume.");
        }
        finally
        {
            mixer.SetApp(target, target.Volume, target.Muted);
            app.Shutdown();
        }
        Console.WriteLine("PASS: the mixer controls the live session on the default output.");
        return 0;

        DesktopAudioService.AppVolume? FindSession(string endpointId) =>
            mixer.Apps().FirstOrDefault(session => session.Active &&
                session.ProcessId == Environment.ProcessId && session.EndpointId == endpointId);

        static WasapiOut StartSilence(MMDevice endpoint)
        {
            var output = new WasapiOut(endpoint, AudioClientShareMode.Shared, true, 80);
            output.Init(new SilenceProvider(new WaveFormat(48000, 16, 2)));
            output.Play();
            return output;
        }
    }

    private static int CheckReminderAudio()
    {
        using var audio = new MMDeviceEnumerator();
        using var device = audio.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
        using var first = new WasapiOut(device, AudioClientShareMode.Shared, true, 100);
        using var secondDevice = audio.GetDevice(device.ID);
        using var second = new WasapiOut(secondDevice, AudioClientShareMode.Shared, true, 100);
        var level = device.AudioEndpointVolume;
        float master = level.MasterVolumeLevelScalar;
        bool muted = level.Mute;
        first.Init(new SilenceProvider(new WaveFormat(48000, 16, 2)));
        second.Init(new SilenceProvider(new WaveFormat(16000, 16, 1)));
        first.Play();
        second.Play();
        if (!SpinWait.SpinUntil(() => first.GetPosition() > 0 && second.GetPosition() > 0, 3000))
            throw new InvalidOperationException("Concurrent test streams did not start.");

        string path = System.IO.Path.GetTempFileName();
        try
        {
            var format = new WaveFormat(22050, 16, 1);
            var fixture = new byte[format.AverageBytesPerSecond / 2];
            using (var writer = new WaveFileWriter(path, format))
                writer.Write(fixture, 0, fixture.Length);
            long beforeFirst = first.GetPosition(), beforeSecond = second.GetPosition();
            Task.Run(() => ReminderAudio.PlayWaveAsync(path)).GetAwaiter().GetResult();
            if (first.GetPosition() <= beforeFirst || second.GetPosition() <= beforeSecond
                || master != level.MasterVolumeLevelScalar || muted != level.Mute)
                throw new InvalidOperationException("Reminder playback interfered with a competing stream or master volume.");
        }
        finally { System.IO.File.Delete(path); }
        Console.WriteLine("PASS: shared reminder playback finished alongside two active streams without changing master volume.");
        return 0;
    }

    private static int CheckPlayerVolume()
    {
        using var enumerator = new NAudio.CoreAudioApi.MMDeviceEnumerator();
        using var output = enumerator.GetDefaultAudioEndpoint(NAudio.CoreAudioApi.DataFlow.Render, NAudio.CoreAudioApi.Role.Multimedia);
        var endpoint = output.AudioEndpointVolume;
        float masterVolume = endpoint.MasterVolumeLevelScalar;
        bool masterMuted = endpoint.Mute;
        using var playback = new NAudio.Wave.WasapiOut(output, NAudio.CoreAudioApi.AudioClientShareMode.Shared, true, 80);
        var silence = new NAudio.Wave.SilenceProvider(new NAudio.Wave.WaveFormat(48000, 16, 2));
        playback.Init(silence);
        playback.Play();
        string source = Environment.ProcessPath!;
        PlayerAudioService.Snapshot? original = null;
        if (!SpinWait.SpinUntil(() => (original = PlayerAudioService.ReadOrSet(source)).HasValue, 3000)
            || original is not { } previous)
            throw new Exception("The isolated test player has no CoreAudio session.");

        float target = previous.Volume > .5f ? .35f : .75f;
        try
        {
            PlayerAudioService.ReadOrSet(source, target);
            var actual = PlayerAudioService.ReadOrSet(source);
            if (actual is not { } result || Math.Abs(result.Volume - target) > .001f)
                throw new Exception("The audio session did not reflect the requested player volume.");
            if (PlayerAudioService.ReadOrSet("NoSuchPlayer-" + Guid.NewGuid(), .1f) != null)
                throw new Exception("An unidentified player should never route to the system volume.");
            if (endpoint.MasterVolumeLevelScalar != masterVolume || endpoint.Mute != masterMuted)
                throw new Exception("Player volume changed the system output.");
        }
        finally
        {
            using var mixer = new DesktopAudioService();
            foreach (var session in mixer.Apps().Where(session => session.ProcessId == Environment.ProcessId))
                mixer.SetApp(session, previous.Volume, previous.Muted);
        }
        Console.WriteLine("PASS: live CoreAudio player session volume changed without changing the Windows output volume or mute state.");
        return 0;
    }

    private static int CheckMediaSessions(string[] args) => Task.Run(async () =>
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var manager = await Windows.Media.Control.GlobalSystemMediaTransportControlsSessionManager.RequestAsync().AsTask(timeout.Token);
        var selection = await MediaSessions.ReadAsync(manager, includePaused: true);
        if (args.Length > 1 && (selection?.Track.Title != args[1] || selection.Playback.PlaybackStatus != MediaStatus.Playing))
            throw new InvalidOperationException("The playing browser media fixture was not selected.");
        if (selection == null) Console.WriteLine("No active system media session.");
        else Console.WriteLine($"PASS: {manager.GetSessions().Count} sessions; player detected: " +
            $"{MediaSources.BrowserName(selection.Track.Source) ?? "desktop application"}, " +
            $"{selection.Playback.PlaybackStatus}, source={selection.Track.Source}, seek={selection.Playback.Controls.IsPlaybackPositionEnabled}, " +
            $"player volume={PlayerAudioService.ReadOrSet(selection.Track.Source)?.Volume.ToString("P0") ?? "unavailable"}.");
        return 0;
    }).GetAwaiter().GetResult();

    private static int CheckBrightnessHud()
    {
        void Check(bool passed, string reason) { if (!passed) throw new InvalidOperationException(reason); }
        var oldSettings = JsonSerializer.Deserialize<MainWindow.AppSettings>("{\"LevelHud\":false}")!;
        Check(!(oldSettings.BrightnessIslandHud ?? oldSettings.LevelHud), "Previously disabled brightness stays disabled");
        var mixed = JsonSerializer.Deserialize<MainWindow.AppSettings>("{\"BrightnessIslandHud\":true,\"VolumeIslandHud\":false}")!;
        Check(mixed is { BrightnessIslandHud: true, VolumeIslandHud: false }, "Volume and brightness preferences are independent");
        const string shellWindow = "XamlExplorerHostIslandWindow_WASDK";
        Check(BrightnessIslandService.IsFlyoutSize(shellWindow, 240, 48), "Modern shell indicator is accepted");
        Check(!BrightnessIslandService.IsFlyoutSize(shellWindow, 0, 0) &&
            !BrightnessIslandService.IsFlyoutSize(shellWindow, 460, 550) &&
            !BrightnessIslandService.IsFlyoutSize("OtherWindow", 240, 48), "Idle Shell, Quick Settings and unrelated windows cannot be hidden");
        Check(BrightnessIslandService.CanHideFlyout(1000, 850, 0) &&
            !BrightnessIslandService.CanHideFlyout(1000, 850, 920) &&
            !BrightnessIslandService.CanHideFlyout(1000, 300, 0), "Only recent brightness without a competing volume key can hide the indicator");
        int shown = 0;
        using var service = new BrightnessIslandService(Dispatcher.CurrentDispatcher, value => { shown = value; return true; });
        service.SetEnabled(true);
        long now = Environment.TickCount64;
        service.UpdateBrightness(30, now);
        Check(shown == 0, "Initial brightness is only a baseline");
        service.UpdateBrightness(41, now + 2, fromEvent: true);
        service.UpdateBrightness(34, now + 1);
        Check(shown == 41, "New brightness appears immediately and an older poll cannot overwrite it");
        service.SetEnabled(false);
        service.UpdateBrightness(52, now + 3, fromEvent: true);
        Check(shown == 41, "Disabling stops display updates and removes the Shell hooks");
        Console.WriteLine("PASS: independent brightness setting, immediate updates and scoped flyout suppression.");
        return 0;
    }

    private static int CheckWindowsVolumeControls()
    {
        using var enumerator = new MMDeviceEnumerator();
        using var device = enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
        var endpoint = device.AudioEndpointVolume;
        float original = endpoint.MasterVolumeLevelScalar;
        bool originalMute = endpoint.Mute;
        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        var window = new MainWindow { ShowActivated = false, Left = -10000, Top = -10000 };
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        T Handler<T>(string name) where T : Delegate => typeof(MainWindow).GetMethod(name, flags)!.CreateDelegate<T>(window);
        void Set(string name, object? value) => typeof(MainWindow).GetField(name, flags)!.SetValue(window, value);
        T Field<T>(string name) => (T)typeof(MainWindow).GetField(name, flags)!.GetValue(window)!;
        void Call(string name, params object?[] args) => typeof(MainWindow).GetMethod(name, flags)!.Invoke(window, args);
        window.Loaded -= Handler<RoutedEventHandler>("Window_Loaded");
        window.Closing -= Handler<CancelEventHandler>("Window_Closing");
        window.Closed -= Handler<EventHandler>("Window_Closed");
        using var service = new VolumeIslandService(false);
        Set("_volumeIsland", service);
        service.Changed += Handler<Action<VolumeIslandService.Snapshot>>("VolumeChanged");

        void WaitFor(Func<bool> condition, string failure)
        {
            var frame = new DispatcherFrame();
            var clock = System.Diagnostics.Stopwatch.StartNew();
            var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(20) };
            timer.Tick += (_, _) => frame.Continue = !condition() && clock.Elapsed < TimeSpan.FromSeconds(4);
            timer.Start();
            Dispatcher.PushFrame(frame);
            timer.Stop();
            if (!condition()) throw new InvalidOperationException(failure);
        }

        void Move(Slider slider, string label)
        {
            WaitFor(() => slider.IsVisible && slider.IsEnabled && Math.Abs(slider.Value - endpoint.MasterVolumeLevelScalar * 100) <= .51,
                $"{label} did not display the live endpoint volume.");
            double before = slider.Value;
            double target = before < 96 ? before + 4 : before - 4;
            slider.Value = target;
            WaitFor(() => Math.Abs(endpoint.MasterVolumeLevelScalar - target / 100) < .001,
                $"{label} did not change the Windows endpoint volume.");
            slider.Value = before;
            WaitFor(() => Math.Abs(endpoint.MasterVolumeLevelScalar - before / 100) < .001,
                $"{label} did not restore the test level.");
        }

        try
        {
            window.Show();
            Call("OpenFeaturePage", "music");
            Set("_hasPlayerMedia", true);
            Call("UpdatePlayerControlVisibility");
            Move(Field<Slider>("_musicMaster"), "Music page slider");
            Call("OpenFeaturePage", "system");
            Move(Field<Slider>("_systemMaster"), "System page slider");
            Call("OpenVolume_Click", window, new RoutedEventArgs());
            Move((Slider)window.FindName("VolumeHudSlider"), "Volume capsule slider");
            Console.WriteLine($"PASS: Music, System, and the volume capsule changed the Windows output ({device.FriendlyName}).");
            return 0;
        }
        finally
        {
            service.Dispose();
            endpoint.MasterVolumeLevelScalar = original;
            endpoint.Mute = originalMute;
            window.Close();
            app.Shutdown();
        }
    }

    private static int CheckAudioMuteRecovery()
    {
        using var devices = new MMDeviceEnumerator();
        using var device = devices.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
        var originalMaster = (device.AudioEndpointVolume.MasterVolumeLevelScalar, device.AudioEndpointVolume.Mute);
        string directory = System.IO.Directory.CreateTempSubdirectory("IslandAudioMute-").FullName;
        string journal = System.IO.Path.Combine(directory, "audio-mute.json");
        var seen = new HashSet<string>();

        using var playing = StartStream(out var playingSession);
        using var alreadyMuted = StartStream(out var mutedSession);
        using (playingSession)
        using (mutedSession)
        try
        {
            playingSession.SimpleAudioVolume.Volume = .35f;
            playingSession.SimpleAudioVolume.Mute = true;
            mutedSession.SimpleAudioVolume.Mute = true;
            var entry = new AudioMuteRecovery.MutedSession(device.ID, playingSession.GetSessionIdentifier,
                playingSession.GetSessionInstanceIdentifier);
            System.IO.File.WriteAllText(journal, JsonSerializer.Serialize(new[] { entry }));
            using var recovery = new AudioMuteRecovery(journal);
            recovery.Restore(devices);
            if (recovery.HasPendingRestore || playingSession.SimpleAudioVolume.Mute ||
                Math.Abs(playingSession.SimpleAudioVolume.Volume - .35f) > .001f ||
                !mutedSession.SimpleAudioVolume.Mute || originalMaster !=
                (device.AudioEndpointVolume.MasterVolumeLevelScalar, device.AudioEndpointVolume.Mute))
                throw new InvalidOperationException("Recovery must clear only the previous version's recorded mute.");
        }
        finally
        {
            using (var recovery = new AudioMuteRecovery(journal)) recovery.Restore(devices);
            foreach (string name in new[] { journal, journal + ".lock", journal + ".tmp" }) System.IO.File.Delete(name);
            System.IO.Directory.Delete(directory);
        }
        Console.WriteLine($"PASS: recovered a journaled session on {device.FriendlyName}. An independently muted session and Windows volume retained their settings.");
        return 0;

        AudioClient StartStream(out AudioSessionControl session)
        {
            using var endpoint = devices.GetDevice(device.ID);
            var stream = endpoint.AudioClient;
            try
            {
                stream.Initialize(AudioClientShareMode.Shared, 0, 2_000_000, 0, stream.MixFormat, Guid.NewGuid());
                stream.AudioRenderClient.GetBuffer(stream.BufferSize);
                stream.AudioRenderClient.ReleaseBuffer(stream.BufferSize, AudioClientBufferFlags.Silent);
                stream.Start();
                var manager = device.AudioSessionManager;
                long end = Environment.TickCount64 + 3000;
                do
                {
                    manager.RefreshSessions();
                    var sessions = manager.Sessions;
                    for (int i = 0; i < sessions.Count; i++)
                    {
                        var candidate = sessions[i];
                        if (!candidate.IsSystemSoundsSession && candidate.GetProcessID == Environment.ProcessId &&
                            candidate.State == NAudio.CoreAudioApi.Interfaces.AudioSessionState.AudioSessionStateActive &&
                            seen.Add(candidate.GetSessionInstanceIdentifier))
                        {
                            session = candidate;
                            return stream;
                        }
                        candidate.Dispose();
                    }
                    Thread.Sleep(20);
                } while (Environment.TickCount64 < end);
                throw new InvalidOperationException("The temporary WASAPI session did not start.");
            }
            catch { stream.Dispose(); throw; }
        }

    }

    private static int CheckIsolatedWindowsVolume()
    {
        using var devices = new MMDeviceEnumerator();
        using var primary = devices.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
        var outputs = devices.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active).ToArray();
        var master = primary.AudioEndpointVolume;
        var original = (master.MasterVolumeLevelScalar, master.Mute);
        try
        {
            var secondary = outputs.FirstOrDefault(output => output.ID != primary.ID)
                ?? throw new InvalidOperationException("Connect a second output for this check.");
            var otherVolume = secondary.AudioEndpointVolume;
            var other = (otherVolume.MasterVolumeLevelScalar, otherVolume.Mute);
            using var service = new VolumeIslandService(false);
            if (!SpinWait.SpinUntil(() => service.Available, 5000))
                throw new InvalidOperationException("Volume service did not start.");
            service.SetVolume(0);
            Verify(level => level == 0, "The default endpoint did not reach 0%.");
            service.SetVolume(20);
            Verify(level => Math.Abs(level - .2f) <= .01f && !master.Mute, "The default endpoint did not recover from 0%.");
            service.ToggleMute();
            Verify(_ => master.Mute, "Mute did not activate on the default endpoint.");
            service.ToggleMute();
            Verify(_ => !master.Mute, "Mute did not clear on the default endpoint.");
            Console.WriteLine($"PASS: {primary.FriendlyName} followed volume and mute. {secondary.FriendlyName} kept its settings.");

            void Verify(Func<float, bool> ready, string failure)
            {
                if (!SpinWait.SpinUntil(() => ready(master.MasterVolumeLevelScalar), 4500))
                    throw new InvalidOperationException(failure);
                if (other != (otherVolume.MasterVolumeLevelScalar, otherVolume.Mute))
                    throw new InvalidOperationException("A default-output command changed another device.");
            }
        }
        finally
        {
            master.MasterVolumeLevelScalar = original.Item1;
            master.Mute = original.Item2;
            foreach (var output in outputs) output.Dispose();
        }
        return 0;
    }


    private static int CheckVolumeOutputChange()
    {
        using var devices = new MMDeviceEnumerator();
        using var output = devices.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
        var volume = output.AudioEndpointVolume;
        var expected = new VolumeIslandService.Snapshot(volume.MasterVolumeLevelScalar, volume.Mute);
        using var service = new VolumeIslandService(true);
        if (!SpinWait.SpinUntil(() => service.Available, 5000))
            throw new InvalidOperationException("The playback endpoint is unavailable.");

        var previousOutput = typeof(VolumeIslandService).GetField("_masterEndpointId", BindingFlags.Instance | BindingFlags.NonPublic)!;
        previousOutput.SetValue(service, "previous-playback-output");
        var received = new TaskCompletionSource<VolumeIslandService.Snapshot>();
        service.Changed += snapshot => received.TrySetResult(snapshot);
        service.OnDefaultDeviceChanged(DataFlow.Render, Role.Multimedia, output.ID);
        if (!received.Task.Wait(TimeSpan.FromSeconds(4)) || received.Task.Result != expected ||
            new VolumeIslandService.Snapshot(volume.MasterVolumeLevelScalar, volume.Mute) != expected)
            throw new InvalidOperationException("A playback switch must show the existing volume and mute without changing them.");
        Console.WriteLine($"PASS: switching to {output.FriendlyName} published its current level of {expected.Volume:P0}.");
        return 0;
    }

    private static int CheckVolumeEvents()
    {
        using var service = new VolumeIslandService(false);
        if (!SpinWait.SpinUntil(() => service.Available, 5000)) throw new Exception("CoreAudio endpoint/hook not ready");
        using var enumerator = new NAudio.CoreAudioApi.MMDeviceEnumerator();
        using var device = enumerator.GetDefaultAudioEndpoint(NAudio.CoreAudioApi.DataFlow.Render, NAudio.CoreAudioApi.Role.Multimedia);
        var endpoint = device.AudioEndpointVolume;
        float original = endpoint.MasterVolumeLevelScalar;
        bool originalMute = endpoint.Mute;
        using var received = new AutoResetEvent(false);
        VolumeIslandService.Snapshot latest = default;
        service.Changed += snapshot => { latest = snapshot; received.Set(); };
        bool WaitFor(Func<VolumeIslandService.Snapshot, bool> match)
        {
            var deadline = System.Diagnostics.Stopwatch.StartNew();
            while (deadline.ElapsedMilliseconds < 1500)
            {
                if (!received.WaitOne((int)Math.Max(1, 1500 - deadline.ElapsedMilliseconds))) return false;
                if (match(latest)) return true;
            }
            return false;
        }
        try
        {
            // A single percentage point may round to the same Bluetooth volume step.
            endpoint.MasterVolumeLevelScalar = original < .95f ? original + .05f : original - .05f;
            if (received.WaitOne(150)) throw new Exception("Disabled service published a HUD event");
            service.Enabled = true;
            var watch = System.Diagnostics.Stopwatch.StartNew();
            endpoint.MasterVolumeLevelScalar = original;
            if (!WaitFor(snapshot => Math.Abs(snapshot.Volume - original) < .001)) throw new Exception("Endpoint callback did not arrive");
            double latency = watch.Elapsed.TotalMilliseconds;
            if (Math.Abs(latest.Volume - original) > .001) throw new Exception("Wrong endpoint snapshot");
            endpoint.Mute = !originalMute;
            if (!WaitFor(snapshot => snapshot.Muted != originalMute)) throw new Exception("Mute-only callback did not arrive");
            service.Enabled = false;
            received.Reset();
            endpoint.Mute = originalMute;
            if (received.WaitOne(150)) throw new Exception("Disabling did not restore passthrough mode");
            if (!service.RequestSnapshot() || !WaitFor(snapshot => Math.Abs(snapshot.Volume - original) < .001))
                throw new Exception("Manual volume control cannot open with automatic HUD disabled");
            if (service.SetVolume(double.NaN)) throw new Exception("Invalid volume accepted");
            double target = original < .95f ? Math.Round(original * 100) + 5 : Math.Round(original * 100) - 5;
            for (int i = 0; i < 300; i++) service.SetVolume(i % 2 == 0 ? Math.Round(original * 100) : target);
            service.SetVolume(target);
            if (!WaitFor(snapshot => Math.Abs(snapshot.Volume - target / 100) <= .01 && !snapshot.Muted)
                || Math.Abs(endpoint.MasterVolumeLevelScalar - target / 100) > .01)
                throw new Exception("Slider burst failed to apply the latest endpoint volume");
            service.ToggleMute();
            if (!WaitFor(snapshot => snapshot.Muted)) throw new Exception("Manual mute failed");
            service.ToggleMute();
            if (!WaitFor(snapshot => !snapshot.Muted)) throw new Exception("Manual unmute failed");
            // Stop all queued work before restoring the user's exact original level.
            service.Dispose();
            Console.WriteLine($"PASS: real endpoint callbacks, mute-only changes, disabled mode, hook ready; callback {latency:0.0} ms; original sound restored.");
            return 0;
        }
        finally { service.Enabled = false; endpoint.MasterVolumeLevelScalar = original; endpoint.Mute = originalMute; }
    }

    private static int CheckPublishedRelease()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(10));
        var release = GitHubUpdateService.CheckAsync(timeout.Token).GetAwaiter().GetResult();
        if (release.Version.ToString(3) != GitHubUpdateService.CurrentVersion.ToString(3) || release.InstallerName != GitHubUpdateService.InstallerFileName)
            throw new Exception("Unexpected published release");
        string path = GitHubUpdateService.DownloadAsync(release, new Progress<double>(), timeout.Token).GetAwaiter().GetResult();
        Console.WriteLine($"PASS: public latest release {release.Version}, installer {release.InstallerName}, real download, SHA-256 and publisher signature verified; {new System.IO.FileInfo(path).Length} bytes.");
        return 0;
    }
}

internal sealed class ManualTime : TimeProvider
{
    private long _ticks;
    public override long TimestampFrequency => TimeSpan.TicksPerSecond;
    public override long GetTimestamp() => _ticks;
    internal void Advance(int seconds) => _ticks += TimeSpan.FromSeconds(seconds).Ticks;
}

internal sealed class LyricsResponseHandler(bool search = false) : System.Net.Http.HttpMessageHandler
{
    protected override Task<System.Net.Http.HttpResponseMessage> SendAsync(System.Net.Http.HttpRequestMessage request, CancellationToken cancellationToken)
    {
        if (!request.Headers.UserAgent.ToString().StartsWith("OC-DynamicIsland/"))
            throw new InvalidOperationException("LRCLIB client must be identified");
        if (search && request.RequestUri?.AbsolutePath == "/api/get")
            return Task.FromResult(new System.Net.Http.HttpResponseMessage(System.Net.HttpStatusCode.NotFound));
        string json = search ? """
            [
              {"trackName":"Много дыма","artistName":"Another artist","duration":180,"syncedLyrics":"[00:01]Unrelated"},
              {"trackName":"Mnogo dyma","artistName":"FedElmid","duration":183,"plainLyrics":"Matched lyrics","syncedLyrics":"[00:01]Matched line"}
            ]
            """ : JsonSerializer.Serialize(new { syncedLyrics = "[00:01.50]Synced line" });
        return Task.FromResult(new System.Net.Http.HttpResponseMessage(System.Net.HttpStatusCode.OK)
        {
            Content = new System.Net.Http.StringContent(json)
        });
    }
}
