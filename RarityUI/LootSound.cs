using System;
using System.IO;
using Dalamud.Game.Config;
using FFXIVClientStructs.FFXIV.Client.UI;
using NAudio.Vorbis;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;

namespace RarityUI;

/// <summary>
/// Plays an .ogg file from the plugin's Data folder (NAudio + NAudio.Vorbis), at the game's own volume:
///   volume = Master Volume x System Sounds volume (both 0-100 in the game's Sound settings),
///   and silent if either is muted, or if the game is in the background and
///   "Play sounds while window is inactive" is off.
/// The volume is read every time a sound plays, so changes to the game's settings apply to the next sound.
///
/// It can also play one of the game's own sound effects (UIGlobals.PlaySoundEffect, like Eureka Linker does);
/// the game handles their volume itself.
/// </summary>
public sealed class LootSound : IDisposable
{
    /// <summary>Id used in Configuration.LootSoundEffect for Data/sound2.ogg. Game sound effects use their own ids.</summary>
    public const int Sound2Ogg = 0;

    /// <summary>Default sound for new configs, and the fallback for unknown ids: game sound effect 36.</summary>
    public const int DefaultEffect = 36;

    /// <summary>
    /// Every sound in the settings dropdown: (id saved in Configuration.LootSoundEffect, label).
    /// 0 = our .ogg file; 36-52 = game sound effects (37-52 are the chat sounds &lt;se.1&gt; to &lt;se.16&gt;).
    /// To add another .ogg: give it a new negative id here and a file name in FileFor.
    /// </summary>
    public static readonly (int Id, string Name)[] Options = BuildOptions();

    private static (int, string)[] BuildOptions()
    {
        var options = new (int, string)[18];
        options[0] = (Sound2Ogg, "Sound 2 (sound2.ogg)");
        options[1] = (DefaultEffect, $"Game sound {DefaultEffect} (default)");
        for (var se = 1; se <= 16; se++)
            options[se + 1] = (se + 36, $"Game sound <se.{se}>");
        return options;
    }

    /// <summary>Label for a saved id (falls back to the default's label if the id isn't in the list).</summary>
    public static string NameOf(int id)
    {
        foreach (var (optionId, name) in Options)
            if (optionId == id)
                return name;
        return Options[1].Name; // the default, game sound 36
    }

    /// <summary>.ogg file in the Data folder for our own sound ids, or null for a game sound effect.</summary>
    private static string? FileFor(int id) => id switch
    {
        Sound2Ogg => "sound2.ogg",
        _ => null,
    };

    /// <summary>
    /// Play a sound by its id from Options. Call on the game's main thread (framework update or ImGui draw),
    /// because game sound effects go through the game's own UI code.
    /// </summary>
    public void PlayEffect(int id)
    {
        var file = FileFor(id);
        if (file != null)
        {
            Play(file);
            return;
        }

        if (id is >= 36 and <= 52)
        {
            unsafe { UIGlobals.PlaySoundEffect((uint)id); }
            return;
        }

        // Unknown id (e.g. an old config value): use the default.
        unsafe { UIGlobals.PlaySoundEffect(DefaultEffect); }
    }

    private readonly string dataDirectory;

    // The sound currently playing (only one at a time; a new one stops the old one).
    private WaveOutEvent? output;
    private VorbisWaveReader? reader;

    // PlaybackStopped fires on NAudio's playback thread, so guard output/reader with a lock.
    private readonly object gate = new();

    public LootSound(string dataDirectory)
    {
        this.dataDirectory = dataDirectory;
    }

    /// <summary>Play Data/fileName (e.g. "sound2.ogg") at the game's System Sounds volume. Safe to call from any thread.</summary>
    public void Play(string fileName)
    {
        var volume = GetGameSystemVolume();
        if (volume <= 0)
            return;

        var path = Path.Combine(dataDirectory, fileName);
        if (!File.Exists(path))
        {
            Plugin.Log.Warning($"Sound file not found: {path}");
            return;
        }

        lock (gate)
        try
        {
            Stop();

            reader = new VorbisWaveReader(path);
            var withVolume = new VolumeSampleProvider(reader) { Volume = volume };

            output = new WaveOutEvent();
            output.Init(withVolume);
            output.PlaybackStopped += OnPlaybackStopped;
            output.Play();
        }
        catch (Exception ex)
        {
            Plugin.Log.Error(ex, $"Failed to play {path}");
            Stop();
        }
    }

    /// <summary>
    /// The game's Master x System Sounds volume as 0-1. 0 if either is muted, or if the game window isn't focused
    /// and the game is set to not play sounds in the background.
    /// </summary>
    private static float GetGameSystemVolume()
    {
        var config = Plugin.GameConfig;

        if (config.TryGet(SystemConfigOption.IsSndMaster, out uint masterMuted) && masterMuted != 0)
            return 0;
        if (config.TryGet(SystemConfigOption.IsSndSystem, out uint systemMuted) && systemMuted != 0)
            return 0;
        if (config.TryGet(SystemConfigOption.IsSoundAlways, out uint playInBackground) && playInBackground == 0
            && IsGameWindowInactive())
            return 0;

        var master = config.TryGet(SystemConfigOption.SoundMaster, out uint m) ? m : 100u;
        var system = config.TryGet(SystemConfigOption.SoundSystem, out uint s) ? s : 100u;
        return Math.Clamp(master / 100f * (system / 100f), 0f, 1f);
    }

    private static unsafe bool IsGameWindowInactive()
    {
        var framework = FFXIVClientStructs.FFXIV.Client.System.Framework.Framework.Instance();
        return framework != null && framework->WindowInactive;
    }

    private void OnPlaybackStopped(object? sender, StoppedEventArgs e)
    {
        if (e.Exception != null)
            Plugin.Log.Error(e.Exception, "Sound playback failed");
        lock (gate)
        {
            if (sender == output)
                Stop();
        }
    }

    private void Stop()
    {
        if (output != null)
        {
            output.PlaybackStopped -= OnPlaybackStopped;
            output.Stop();
            output.Dispose();
            output = null;
        }
        reader?.Dispose();
        reader = null;
    }

    public void Dispose()
    {
        lock (gate)
            Stop();
    }
}
