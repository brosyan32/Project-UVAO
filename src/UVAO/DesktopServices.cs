using System;
using System.Diagnostics;
using Windows.Media.Control;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading.Tasks;

namespace UVAO;

internal sealed record Session(int Id, string Title, string Artist, string Source, string Type,
    bool Playing, double Position, double Duration, bool Previous, bool Next, bool Toggle, bool Seek, Windows.Storage.Streams.IRandomAccessStreamReference? Thumbnail)
{
    public bool IsVideo => string.Equals(Type, "Video", StringComparison.OrdinalIgnoreCase);
    public bool IsMusic => string.Equals(Type, "Music", StringComparison.OrdinalIgnoreCase);
}

internal sealed record MediaReply(Session[]? Items, bool Ok, string? Error);

internal sealed class MediaBridge : IDisposable
{
    private GlobalSystemMediaTransportControlsSessionManager? manager;
    private GlobalSystemMediaTransportControlsSession[] current = [];

    public async Task<MediaReply> Send(string action, int id = 0, double seconds = 0)
    {
        try
        {
            manager ??= await GlobalSystemMediaTransportControlsSessionManager.RequestAsync()
                .AsTask().WaitAsync(TimeSpan.FromSeconds(5));
            if (action == "list")
            {
                current = manager.GetSessions().ToArray();
                var items = await Task.WhenAll(current.Select(ReadSession));
                return new(items.OfType<Session>().ToArray(), true, null);
            }

            if (id < 0 || id >= current.Length) return new(null, false, "Медиасессия закрыта");
            var session = current[id];
            bool playing = session.GetPlaybackInfo().PlaybackStatus ==
                GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing;
            var operation = action switch
            {
                "previous" => session.TrySkipPreviousAsync(),
                "next" => session.TrySkipNextAsync(),
                "toggle" => playing ? session.TryPauseAsync() : session.TryPlayAsync(),
                "seek" => session.TryChangePlaybackPositionAsync(TimeSpan.FromSeconds(seconds).Ticks),
                _ => throw new ArgumentOutOfRangeException(nameof(action))
            };
            return new(null, await operation.AsTask().WaitAsync(TimeSpan.FromSeconds(4)), null);
        }
        catch (Exception ex) when (ex is COMException or TimeoutException or UnauthorizedAccessException)
        {
            manager = null;
            current = [];
            return new(null, false, "Медиасессии Windows недоступны");
        }
    }

    private static async Task<Session?> ReadSession(GlobalSystemMediaTransportControlsSession session, int id)
    {
        try
        {
            var info = await session.TryGetMediaPropertiesAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(3));
            var play = session.GetPlaybackInfo();
            var controls = play.Controls;
            var timeline = session.GetTimelineProperties();
            bool playing = play.PlaybackStatus == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing;
            double position = timeline.Position.TotalSeconds;
            double duration = timeline.EndTime.TotalSeconds;
            if (playing && duration > 0 && timeline.LastUpdatedTime.Year > 2000)
                position += Math.Max(0, (DateTimeOffset.UtcNow - timeline.LastUpdatedTime).TotalSeconds)
                    * (play.PlaybackRate ?? 1);
            return new(id, info.Title, info.Artist, session.SourceAppUserModelId,
                (info.PlaybackType ?? play.PlaybackType)?.ToString() ?? "", playing, position, duration,
                controls.IsPreviousEnabled, controls.IsNextEnabled,
                controls.IsPlayPauseToggleEnabled || (playing ? controls.IsPauseEnabled : controls.IsPlayEnabled),
                controls.IsPlaybackPositionEnabled, info.Thumbnail);
        }
        catch (Exception ex) when (ex is COMException or TimeoutException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    public void Dispose()
    {
        manager = null;
        current = [];
    }
}

internal sealed class SystemMonitor
{
    private ulong lastIdle, lastTotal;
    private string? lastAdapter;
    private long lastDown, lastUp, lastTimestamp;

    public (int? Cpu, ulong Used, ulong Total, long DiskUsed, long DiskTotal, string Disk) Read()
    {
        int? cpu = null;
        if (GetSystemTimes(out ulong idle, out ulong kernel, out ulong user))
        {
            ulong total = kernel + user;
            if (lastTotal != 0 && total > lastTotal)
                cpu = (int)Math.Clamp(Math.Round(100 * (1 - (double)(idle - lastIdle) / (total - lastTotal))), 0, 100);
            (lastIdle, lastTotal) = (idle, total);
        }
        var mem = new Memory { Length = (uint)Marshal.SizeOf<Memory>() };
        GlobalMemoryStatusEx(ref mem);
        var drive = new DriveInfo(Path.GetPathRoot(Environment.SystemDirectory)!);
        long size = drive.IsReady ? drive.TotalSize : 0;
        return (cpu, mem.Total - mem.Free, mem.Total, size > 0 ? size - drive.TotalFreeSpace : 0, size, drive.Name[..2]);
    }

    public (string Name, string Speed) Network()
    {
        var adapter = NetworkInterface.GetAllNetworkInterfaces()
            .Where(n => n.OperationalStatus == OperationalStatus.Up && n.NetworkInterfaceType != NetworkInterfaceType.Loopback)
            .Where(n => n.GetIPProperties().GatewayAddresses.Any(a => !a.Address.Equals(System.Net.IPAddress.Any)
                && !a.Address.Equals(System.Net.IPAddress.IPv6Any)))
            .OrderByDescending(n => n.NetworkInterfaceType == NetworkInterfaceType.Tunnel)
            .FirstOrDefault();
        if (adapter is null)
        {
            lastAdapter = null;
            return ("Нет подключения", "Нет активного шлюза");
        }
        var stats = adapter.GetIPStatistics();
        long now = Stopwatch.GetTimestamp();
        double seconds = (now - lastTimestamp) / (double)Stopwatch.Frequency;
        string speed = adapter.Id == lastAdapter && seconds > 0
            ? $"↓ {Math.Max(0, stats.BytesReceived - lastDown) / seconds / 1024:0}   ↑ {Math.Max(0, stats.BytesSent - lastUp) / seconds / 1024:0} КБ/с"
            : adapter.Name;
        (lastAdapter, lastDown, lastUp, lastTimestamp) = (adapter.Id, stats.BytesReceived, stats.BytesSent, now);
        string name = adapter.NetworkInterfaceType switch
        {
            NetworkInterfaceType.Wireless80211 => "Wi-Fi",
            NetworkInterfaceType.Ethernet => "Ethernet",
            NetworkInterfaceType.Tunnel => "Туннель",
            _ => adapter.Name
        };
        return (name, speed);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Memory
    {
        public uint Length, Load;
        public ulong Total, Free, PageTotal, PageFree, VirtualTotal, VirtualFree, Extended;
    }
    [DllImport("kernel32.dll")] private static extern bool GlobalMemoryStatusEx(ref Memory memory);
    [DllImport("kernel32.dll")] private static extern bool GetSystemTimes(out ulong idle, out ulong kernel, out ulong user);
}

internal static class Weather
{
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(8) };

    public static async Task<(string Temperature, string Description)> Read(string city)
    {
        double lat = 55.7558, lon = 37.6173;
        if (!city.Equals("Москва", StringComparison.OrdinalIgnoreCase))
        {
            using var lookup = JsonDocument.Parse(await Http.GetStringAsync(
                $"https://geocoding-api.open-meteo.com/v1/search?name={Uri.EscapeDataString(city)}&count=1&language=ru"));
            if (!lookup.RootElement.TryGetProperty("results", out var matches) || matches.GetArrayLength() == 0)
                return ("—", "Город не найден");
            lat = matches[0].GetProperty("latitude").GetDouble();
            lon = matches[0].GetProperty("longitude").GetDouble();
        }
        var url = FormattableString.Invariant($"https://api.open-meteo.com/v1/forecast?latitude={lat}&longitude={lon}&current=temperature_2m,weather_code");
        using var forecast = JsonDocument.Parse(await Http.GetStringAsync(url));
        var current = forecast.RootElement.GetProperty("current");
        var temperature = current.GetProperty("temperature_2m").GetDouble();
        string summary = current.GetProperty("weather_code").GetInt32() switch
        {
            0 => "Ясно", 1 or 2 => "Малооблачно", 3 => "Облачно",
            45 or 48 => "Туман", >= 51 and <= 57 => "Морось",
            >= 71 and <= 77 or 85 or 86 => "Снег", >= 95 => "Гроза",
            _ => "Дождь"
        };
        return ($"{temperature:+0;-0;0}°", summary);
    }
}

internal static class Audio
{
    private static readonly Guid EndpointId = new("5CDF2C82-841E-4546-9722-0CF74078229A");

    public static float Read() => Access(null);
    public static void Set(float value) => Access(value);

    private static float Access(float? value)
    {
        object? enumerator = null, device = null, volume = null;
        try
        {
            var type = Type.GetTypeFromCLSID(new Guid("BCDE0395-E52F-467C-8E3D-C4579291692E"), true)!;
            enumerator = Activator.CreateInstance(type)!;
            ((Devices)enumerator).GetDefaultAudioEndpoint(0, 1, out Device endpoint);
            device = endpoint;
            endpoint.Activate(EndpointId, 23, IntPtr.Zero, out volume);
            var control = (EndpointVolume)volume;
            if (value is float level) control.SetMasterVolumeLevelScalar(level, Guid.Empty);
            control.GetMasterVolumeLevelScalar(out float result);
            return result;
        }
        finally
        {
            if (volume is not null) Marshal.ReleaseComObject(volume);
            if (device is not null) Marshal.ReleaseComObject(device);
            if (enumerator is not null) Marshal.ReleaseComObject(enumerator);
        }
    }

    [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface Devices
    {
        void EnumAudioEndpoints();
        void GetDefaultAudioEndpoint(int flow, int role, out Device endpoint);
    }
    [ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface Device
    {
        void Activate(in Guid id, int context, IntPtr parameters, [MarshalAs(UnmanagedType.IUnknown)] out object endpoint);
    }
    [ComImport, Guid("5CDF2C82-841E-4546-9722-0CF74078229A"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface EndpointVolume
    {
        void RegisterControlChangeNotify();
        void UnregisterControlChangeNotify();
        void GetChannelCount();
        void SetMasterVolumeLevel();
        void SetMasterVolumeLevelScalar(float value, in Guid context);
        void GetMasterVolumeLevel();
        void GetMasterVolumeLevelScalar(out float value);
    }
}
