using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Media;
using System.Text;

namespace IndieGames.BuildManager.Services;

/// <summary>Optional, quiet interface feedback. Loads the ambient WAV pack when installed.</summary>
public sealed class NavigationSounds : IDisposable
{
    private static readonly Lazy<NavigationSounds> SharedInstance = new(() => new NavigationSounds());
    public static NavigationSounds Shared => SharedInstance.Value;
    public static void DisposeShared() { if (SharedInstance.IsValueCreated) SharedInstance.Value.Dispose(); }

    private readonly Dictionary<string, (MemoryStream Stream, SoundPlayer Player)> _fallback = new();
    private readonly List<SoundPlayer> _ambient = new();
    private readonly Random _random = new();
    private readonly string _setting = Path.Combine(Path.GetDirectoryName(LibraryStorage.SettingsPath)!, "repair-center-sound.txt");
    private SoundPlayer? _playing;
    private int _lastIndex = -1;
    private DateTime _last;
    private bool _disposed;
    public bool Enabled { get; private set; }

    public NavigationSounds()
    {
        try { Enabled = File.Exists(_setting) && File.ReadAllText(_setting).Trim() == "on"; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }

        // Use the packaged WAV files when present; preserve original synthesized sounds as fallback.
        string soundsPath = Path.Combine(AppContext.BaseDirectory, "Sounds");
        if (Directory.Exists(soundsPath))
        {
            foreach (string path in Directory.EnumerateFiles(soundsPath, "*.wav").OrderBy(p => p, StringComparer.OrdinalIgnoreCase))
            {
                try
                {
                    var player = new SoundPlayer(path);
                    player.Load();
                    _ambient.Add(player);
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException or TimeoutException or System.ComponentModel.Win32Exception)
                {
                    // Ignore missing/corrupt files; the built-in sounds remain available.
                }
            }
        }
        Add("navigate", new[] { 220.0, 330.0 }, .16);
        Add("select", new[] { 261.63, 392.0 }, .22);
        Add("preview", new[] { 293.66, 440.0, 587.33 }, .38);
        Add("apply", new[] { 220.0, 329.63, 440.0 }, .46);
    }

    public void SetEnabled(bool enabled)
    {
        if (_disposed) return;
        Enabled = enabled;
        if (!enabled) StopCurrent();
        try { Directory.CreateDirectory(Path.GetDirectoryName(_setting)!); File.WriteAllText(_setting, enabled ? "on" : "off"); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        if (enabled) Play("preview");
    }

    public void Play(string name)
    {
        if (_disposed || !Enabled || DateTime.UtcNow - _last < TimeSpan.FromMilliseconds(160)) return;
        if (!_fallback.ContainsKey(name)) return; // Retain the existing event names/semantics.
        _last = DateTime.UtcNow;
        try
        {
            StopCurrent(); // SoundPlayer.Play is asynchronous; prevent multiple players overlapping.
            if (_ambient.Count > 0)
            {
                int index = _random.Next(_ambient.Count);
                if (_ambient.Count > 1 && index == _lastIndex)
                    index = (index + 1 + _random.Next(_ambient.Count - 1)) % _ambient.Count;
                _lastIndex = index;
                _playing = _ambient[index];
            }
            else _playing = _fallback[name].Player;
            _playing.Play();
        }
        catch (Exception error) when (error is InvalidOperationException or TimeoutException or System.ComponentModel.Win32Exception or IOException) { }
    }

    private void StopCurrent()
    {
        try { _playing?.Stop(); }
        catch (Exception error) when (error is InvalidOperationException or System.ComponentModel.Win32Exception) { }
        _playing = null;
    }

    private void Add(string name, double[] frequencies, double seconds)
    {
        const int rate = 22050;
        int samples = (int)(rate * seconds);
        var stream = new MemoryStream();
        using (var writer = new BinaryWriter(stream, Encoding.ASCII, true))
        {
            writer.Write(Encoding.ASCII.GetBytes("RIFF")); writer.Write(36 + samples * 2);
            writer.Write(Encoding.ASCII.GetBytes("WAVEfmt ")); writer.Write(16); writer.Write((short)1);
            writer.Write((short)1); writer.Write(rate); writer.Write(rate * 2); writer.Write((short)2); writer.Write((short)16);
            writer.Write(Encoding.ASCII.GetBytes("data")); writer.Write(samples * 2);
            for (int i = 0; i < samples; i++)
            {
                double t = (double)i / rate;
                double envelope = Math.Sin(Math.PI * i / samples);
                envelope *= envelope * Math.Exp(-2 * t / seconds);
                double value = frequencies.Sum(f => Math.Sin(2 * Math.PI * f * t) + .18 * Math.Sin(2 * Math.PI * f * 2 * t)) / frequencies.Length;
                writer.Write((short)(short.MaxValue * .10 * envelope * value));
            }
        }
        stream.Position = 0;
        var player = new SoundPlayer(stream);
        try { player.Load(); _fallback[name] = (stream, player); }
        catch (Exception error) when (error is InvalidOperationException or TimeoutException) { player.Dispose(); stream.Dispose(); }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        StopCurrent();
        foreach (var player in _ambient) player.Dispose();
        foreach (var sound in _fallback.Values) { sound.Player.Dispose(); sound.Stream.Dispose(); }
    }
}
