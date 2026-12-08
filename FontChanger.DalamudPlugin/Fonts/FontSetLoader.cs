using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using FontChanger.DalamudPlugin.Fonts.Enums;
using FontChanger.DalamudPlugin.Fonts.Faces;
using FontChanger.DalamudPlugin.Fonts.Records;
using FontChanger.DalamudPlugin.Fonts.Text;
using FontChanger.DalamudPlugin.PluginInterface;
using FontChanger.DalamudPlugin.Utilities;

namespace FontChanger.DalamudPlugin.Fonts;

/// <summary>Watches preset files and builds <see cref="LoadedFontSet"/>s on a background task, coalescing superseded requests.</summary>
internal sealed class FontSetLoader(DirectWriteServices services, SystemFallbackFonts fallbackFonts) : IDisposable
{
    // Edited files may be written in several steps, so they load a little later and a failure keeps the last loaded presets.
    private const long ReloadDelayMs = 500;

    private readonly Lock _sync = new();
    private readonly Dictionary<string, FileSystemWatcher> _presetWatchers = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, FileSystemWatcher> _folderWatchers = new(StringComparer.OrdinalIgnoreCase);

    // Read by the watchers' threads, so it is replaced rather than changed.
    private ImmutableHashSet<string> _watchedPresets = WatchList.None.Presets;

    // When a watched file last changed, written by the watchers' threads. 0 if none did since the fonts were last asked for.
    private long _editedAt;

    private FontRequest? _requested;
    private int _reloads;

    private (FontRequest Request, bool KeepOnFailure)? _pending;
    private bool _running;
    private bool _runningMustApply;
    private long _cancelSerial;
    private bool _stopped;
    private Task _worker = Task.CompletedTask;
    private LoadedFontSet? _ready;
    private (string Status, WatchList? Watch)? _report;

    public string Status { get; private set; } = string.Empty;

    /// <summary>Makes the fonts again from the same settings, at the next framework update.</summary>
    public void Reload() => this._reloads++;

    /// <summary>
    /// At the framework update. Takes what the loader made, and asks it for fonts if the settings changed or a watched file was edited.
    /// </summary>
    /// <returns>The fonts to apply, if any were made since the last call.</returns>
    public LoadedFontSet? Update(Configuration.Configuration configuration)
    {
        Misc.DebugAssertMainThread();
        var request = new FontRequest(configuration.FamilySources, configuration.DisabledFamilies, configuration.SystemFallback, this._reloads);
        var changed = request != this._requested;
        var editedAt = Volatile.Read(ref this._editedAt);
        var ask = changed || (editedAt != 0 && Environment.TickCount64 - editedAt >= ReloadDelayMs);
        if (ask)
        {
            // Unless a file was edited again meanwhile, which then asks again.
            Interlocked.CompareExchange(ref this._editedAt, 0, editedAt);
            this._requested = request;
        }

        LoadedFontSet? fonts;
        (string Status, WatchList? Watch)? report;
        lock (this._sync)
        {
            fonts = this._ready;
            report = this._report;
            this._ready = null;
            this._report = null;
            if (ask && !this._stopped)
            {
                var keep = !changed && (this._pending?.KeepOnFailure ?? true) && !this._runningMustApply;
                if (!keep)
                    this._cancelSerial++;
                this._pending = (request, keep);
                if (!this._running)
                {
                    this._running = true;
                    this._worker = Task.Run(this.RunWorker);
                }
            }
        }

        if (report is { } r)
        {
            this.Status = r.Status;
            if (r.Watch is { } watch)
                this.Watch(watch);
        }

        return fonts;
    }

    /// <summary>Stops watching files and waits for the loader, which stops at its next font.</summary>
    public void Dispose()
    {
        this.Watch(WatchList.None);
        Task worker;
        lock (this._sync)
        {
            this._stopped = true;
            this._pending = null;
            this._cancelSerial++;
            worker = this._worker;
        }

        try
        {
            worker.Wait();
        }
        catch (Exception ex)
        {
            Plugin.Log.Error(ex, "The font loader's last task failed");
        }

        lock (this._sync)
        {
            this._ready?.Dispose();
            this._ready = null;
        }
    }

    private void RunWorker()
    {
        while (true)
        {
            FontRequest request;
            bool keepOnFailure;
            long serial;
            lock (this._sync)
            {
                if (this._stopped || this._pending is not { } next)
                {
                    this._running = false;
                    this._runningMustApply = false;
                    return;
                }

                (request, keepOnFailure) = next;
                this._pending = null;
                this._runningMustApply = !keepOnFailure;
                serial = this._cancelSerial;
            }

            this.LoadOne(request, keepOnFailure, serial);
        }
    }

    private void LoadOne(FontRequest request, bool keepOnFailure, long serial)
    {
        var sources = new FaceSourceCache();
        Dictionary<TextFace, Preset>? faces = null;
        string status;
        WatchList? watch = null;
        try
        {
            (faces, status, watch) = PresetCompiler.Compile(services, sources, request, keepOnFailure);
        }
        catch (Exception ex)
        {
            Plugin.Log.Error(ex, "Loading the presets failed");
            status = $"Loading failed ({ex.Message})";
        }

        // Report watch list and status before building the fonts, which takes longer.
        lock (this._sync)
        {
            if (!this._stopped && this._cancelSerial == serial)
                this._report = (status, watch);
        }

        LoadedFontSet? made = null;
        if (faces is not null)
        {
            try
            {
                made = Build(services, fallbackFonts, sources, faces, request.SystemFallback, () => this.IsStale(serial));
            }
            catch (Exception ex)
            {
                Plugin.Log.Error(ex, "Setting up the fonts failed; the earlier ones stay");
                status = $"Applying failed ({ex.Message}); keeping the last loaded";
                lock (this._sync)
                {
                    if (!this._stopped && this._cancelSerial == serial)
                        this._report = (status, watch);
                }
            }
        }
        else
        {
            sources.Dispose();
        }

        // Swapped, so that stale fonts are disposed after the lock.
        lock (this._sync)
        {
            if (!this._stopped && this._cancelSerial == serial && made is not null)
                (this._ready, made) = (made, this._ready);
        }

        made?.Dispose();
    }

    /// <summary>A font that can't be made is left out with a warning. Takes ownership of <paramref name="sources"/>.</summary>
    /// <returns>Null once <paramref name="stale"/>.</returns>
    private static LoadedFontSet? Build(
        DirectWriteServices services,
        SystemFallbackFonts fallbackFonts,
        FaceSourceCache sources,
        Dictionary<TextFace, Preset> faces,
        bool systemFallback,
        Func<bool> stale)
    {
        var set = LoadedFontSet.CreateGame(services, systemFallback, fallbackFonts, sources);
        var complete = false;
        try
        {
            set.Game.Prepare();
            foreach (var (face, preset) in faces)
            {
                var fonts = new Dictionary<string, LoadedFont>(StringComparer.OrdinalIgnoreCase);
                set.Faces[face] = fonts;
                foreach (var (name, def) in preset.Fonts)
                {
                    if (stale())
                        return null;
                    try
                    {
                        var font = new LoadedFont(services, def, systemFallback, fallbackFonts, set.Sources);
                        font.Prepare();
                        fonts[name] = font;
                    }
                    catch (Exception ex)
                    {
                        Plugin.Log.Warning(ex, "The font {name} can't be set up; its text falls back", name);
                    }
                }

                if (fonts.Count == 0)
                    set.Faces.Remove(face);
            }

            complete = !stale();
            return complete ? set : null;
        }
        finally
        {
            if (!complete)
                set.Dispose();
        }
    }

    private bool IsStale(long serial) => Volatile.Read(ref this._stopped) || Interlocked.Read(ref this._cancelSerial) != serial;

    private void Watch(WatchList watch)
    {
        this._watchedPresets = watch.Presets;
        Watch(this._presetWatchers, watch.PresetFolders, this.OnPresetChanged);
        Watch(this._folderWatchers, watch.GlyphImageFolders, this.OnGlyphImageChanged);
    }

    private static void Watch(Dictionary<string, FileSystemWatcher> watchers, ImmutableHashSet<string> folders, FileSystemEventHandler onChanged)
    {
        foreach (var folder in watchers.Keys.Where(f => !folders.Contains(f)).ToList())
        {
            watchers[folder].Dispose();
            watchers.Remove(folder);
        }

        foreach (var folder in folders.Where(f => !watchers.ContainsKey(f)))
        {
            FileSystemWatcher? w = null;
            try
            {
                w = new(folder) { NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.Size | NotifyFilters.FileName };
                w.Changed += onChanged;
                w.Created += onChanged;
                w.Deleted += onChanged;
                w.Renamed += onChanged.Invoke;
                w.EnableRaisingEvents = true;
                watchers.Add(folder, w);
            }
            catch (Exception ex)
            {
                // The folder may be gone since the loader looked for it.
                w?.Dispose();
                Plugin.Log.Warning(ex, "Watching {folder} failed", folder);
            }
        }
    }

    private void OnPresetChanged(object sender, FileSystemEventArgs e)
    {
        var watched = this._watchedPresets;
        if (watched.Contains(e.FullPath) || (e is RenamedEventArgs r && watched.Contains(r.OldFullPath)))
            this.MarkEdited();
    }

    private void OnGlyphImageChanged(object sender, FileSystemEventArgs e) => this.MarkEdited();

    private void MarkEdited() => Volatile.Write(ref this._editedAt, Environment.TickCount64);
}
