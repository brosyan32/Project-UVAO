using System;
using System.Diagnostics;
using System.IO;
using NAudio.CoreAudioApi;

namespace UVAO;

internal static class MediaVolume
{
    public static float? Access(string? source, float? level = null)
    {
        if (string.IsNullOrWhiteSpace(source)) return null;
        var id = source.ToLowerInvariant();
        string exe = id.Contains("chrome") ? "chrome" : id.Contains("msedge") ? "msedge" :
            id.Contains("firefox") ? "firefox" : id.Contains("spotify") ? "spotify" :
            Path.GetFileNameWithoutExtension(source.Split('!')[0]);
        using var devices = new MMDeviceEnumerator();
        using var endpoint = devices.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
        var sessions = endpoint.AudioSessionManager.Sessions;
        float? result = null;
        for (int i = 0; i < sessions.Count; i++)
        {
            using var audio = sessions[i];
            try
            {
                using var process = Process.GetProcessById((int)audio.GetProcessID);
                if (!process.ProcessName.Equals(exe, StringComparison.OrdinalIgnoreCase)) continue;
                var control = audio.SimpleAudioVolume;
                if (level.HasValue) control.Volume = level.Value;
                result ??= control.Volume;
            }
            catch (ArgumentException) { }
        }
        return result;
    }
}
