using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using allstarr.Core.Storage;

namespace allstarr.Core.ClientApi;

public sealed record KaraokeManifest(
    [property: JsonPropertyName("version")] string Version,
    [property: JsonPropertyName("sha256")] string Sha256,
    [property: JsonPropertyName("sizeBytes")] long SizeBytes,
    [property: JsonPropertyName("computeUnits")] string ComputeUnits,
    [property: JsonPropertyName("file")] string File,
    [property: JsonPropertyName("format")] string Format,
    [property: JsonPropertyName("license")] string License,
    [property: JsonPropertyName("source")] string? Source = null);

public sealed record ValidatedKaraokeModel(
    string Version,
    string Sha256,
    long SizeBytes,
    string ComputeUnits,
    string Format,
    string License,
    string FileName,
    string PhysicalPath,
    DateTime ManifestLastWriteTimeUtc);

public interface IKaraokeModelService
{
    bool IsAvailable { get; }
    KaraokeModelMetadata? GetCurrentModelMetadata();
    ValidatedKaraokeModel? GetCurrentModel();
    ValidatedKaraokeModel? GetModel(string version);
    Task ScanAsync(CancellationToken cancellationToken = default);
}

public sealed class KaraokeModelService : IKaraokeModelService, IHostedService, IDisposable
{
    private readonly string _modelsDirectory;
    private readonly ILogger<KaraokeModelService> _logger;
    private readonly CancellationTokenSource _cts = new();
    private readonly SemaphoreSlim _scanLock = new(1, 1);
    private FileSystemWatcher? _watcher;
    private long _lastMtimeFingerprint = -1;
    private string? _lastLoggedReason;
    private ValidatedKaraokeModel? _activeModel;
    private Dictionary<string, ValidatedKaraokeModel> _validatedModels = new(StringComparer.Ordinal);
    private bool _initialScanCompleted;
    private bool _disposed;
    private int _hashedFiles;

    /// <summary>How many model files have been hashed since startup; requests must never add to it.</summary>
    internal int HashedFileCount => Volatile.Read(ref _hashedFiles);

    public KaraokeModelService(StorageOptions storageOptions, ILogger<KaraokeModelService> logger)
    {
        _logger = logger;
        _modelsDirectory = Path.Combine(Path.GetFullPath(storageOptions.DataDirectory), "models", "karaoke");
    }

    public bool IsAvailable
    {
        get
        {
            CheckFolderMtime();
            return _activeModel != null;
        }
    }

    public KaraokeModelMetadata? GetCurrentModelMetadata()
    {
        CheckFolderMtime();
        var model = _activeModel;
        if (model == null) return null;
        return new KaraokeModelMetadata(
            model.Version,
            model.Sha256,
            model.SizeBytes,
            model.ComputeUnits,
            model.Format,
            $"/allstarr/v1/models/karaoke/{model.Version}/file",
            model.License);
    }

    public ValidatedKaraokeModel? GetCurrentModel()
    {
        CheckFolderMtime();
        return _activeModel;
    }

    public ValidatedKaraokeModel? GetModel(string version)
    {
        if (!IsSafePathSegment(version)) return null;
        CheckFolderMtime();
        if (_validatedModels.TryGetValue(version, out var model) && File.Exists(model.PhysicalPath))
        {
            return model;
        }
        return null;
    }

    public static bool IsSafePathSegment(string? segment)
    {
        if (string.IsNullOrWhiteSpace(segment)) return false;
        if (segment is "." or "..") return false;
        if (segment.Contains('/') || segment.Contains('\\')) return false;
        if (segment.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0) return false;
        if (segment.IndexOfAny(Path.GetInvalidPathChars()) >= 0) return false;
        return true;
    }

    private void CheckFolderMtime()
    {
        if (!_initialScanCompleted || _disposed) return;
        // Noted before the scan, so the requests that come while it reads the models don't each queue another one.
        var current = GetFolderMtimeFingerprint();
        if (Interlocked.Exchange(ref _lastMtimeFingerprint, current) != current)
            _ = Task.Run(() => ScanAsync(_cts.Token), CancellationToken.None);
    }

    private long GetFolderMtimeFingerprint()
    {
        try
        {
            if (!Directory.Exists(_modelsDirectory)) return 0;
            var hash = new HashCode();
            hash.Add(Directory.GetLastWriteTimeUtc(_modelsDirectory).Ticks);
            foreach (var subDir in Directory.EnumerateDirectories(_modelsDirectory))
            {
                var dirInfo = new DirectoryInfo(subDir);
                hash.Add(dirInfo.Name);
                hash.Add(dirInfo.LastWriteTimeUtc.Ticks);
                var manifestPath = Path.Combine(subDir, "manifest.json");
                if (File.Exists(manifestPath))
                {
                    hash.Add(File.GetLastWriteTimeUtc(manifestPath).Ticks);
                    hash.Add(new FileInfo(manifestPath).Length);
                }
            }
            return hash.ToHashCode();
        }
        catch
        {
            return 0;
        }
    }

    public async Task ScanAsync(CancellationToken cancellationToken = default)
    {
        await _scanLock.WaitAsync(cancellationToken);
        try
        {
            EnsureWatcher();
            var models = new Dictionary<string, ValidatedKaraokeModel>(StringComparer.Ordinal);
            var reason = "No karaoke model versions found.";
            if (!Directory.Exists(_modelsDirectory)) reason = "Karaoke models directory does not exist.";
            else
                foreach (var directory in Directory.EnumerateDirectories(_modelsDirectory).ToArray())
                {
                    var (model, problem) = await ReadModelAsync(directory, cancellationToken);
                    if (model != null) models[model.Version] = model;
                    else reason = problem;
                }

            _validatedModels = models;
            _activeModel = models.Values.OrderByDescending(model => model.ManifestLastWriteTimeUtc).FirstOrDefault();
            if (_activeModel != null)
            {
                _lastLoggedReason = null;
                _logger.LogInformation("Karaoke model '{Version}' is available.", _activeModel.Version);
            }
            else if (_lastLoggedReason != reason)
            {
                _lastLoggedReason = reason;
                _logger.LogInformation("Karaoke model is not available: {Reason}", reason);
            }

            _lastMtimeFingerprint = GetFolderMtimeFingerprint();
            _initialScanCompleted = true;
        }
        finally
        {
            _scanLock.Release();
        }
    }

    // The model in one version's directory, or why it can't be used.
    private async Task<(ValidatedKaraokeModel? Model, string Problem)> ReadModelAsync(string directory, CancellationToken cancellationToken)
    {
        var name = Path.GetFileName(directory);
        if (!IsSafePathSegment(name)) return (null, $"Directory '{name}' is not a safe version path segment.");
        var manifestPath = Path.Combine(directory, "manifest.json");
        if (!File.Exists(manifestPath)) return (null, $"manifest.json missing in '{name}'.");

        KaraokeManifest? manifest;
        try
        {
            await using var stream = File.OpenRead(manifestPath);
            manifest = await JsonSerializer.DeserializeAsync<KaraokeManifest>(stream, ClientApiContract.JsonOptions, cancellationToken);
        }
        catch (Exception ex) { return (null, $"Failed to parse manifest.json in '{name}': {ex.Message}"); }
        if (manifest == null || !IsSafePathSegment(manifest.Version) || manifest.Version != name || string.IsNullOrWhiteSpace(manifest.Sha256) ||
            manifest.SizeBytes <= 0 || string.IsNullOrWhiteSpace(manifest.ComputeUnits) || !IsSafePathSegment(manifest.File) ||
            string.IsNullOrWhiteSpace(manifest.Format) || string.IsNullOrWhiteSpace(manifest.License))
            return (null, $"Invalid manifest.json content in '{name}'.");

        var file = new FileInfo(Path.Combine(directory, manifest.File));
        if (!file.Exists) return (null, $"Model file '{manifest.File}' does not exist in '{name}'.");
        if (file.Length != manifest.SizeBytes)
            return (null, $"Model file size mismatch in '{name}': expected {manifest.SizeBytes}, found {file.Length}.");
        string sha256;
        try
        {
            await using var stream = file.OpenRead();
            Interlocked.Increment(ref _hashedFiles);
            sha256 = Convert.ToHexStringLower(await SHA256.HashDataAsync(stream, cancellationToken));
        }
        catch (Exception ex) { return (null, $"Failed to hash model file in '{name}': {ex.Message}"); }
        if (!string.Equals(sha256, manifest.Sha256.Trim(), StringComparison.OrdinalIgnoreCase))
            return (null, $"Model file SHA-256 mismatch in '{name}': expected {manifest.Sha256}, calculated {sha256}.");

        return (new(manifest.Version, sha256, manifest.SizeBytes, manifest.ComputeUnits, manifest.Format, manifest.License, manifest.File,
            Path.Combine(directory, manifest.File), File.GetLastWriteTimeUtc(manifestPath)), "");
    }

    private void EnsureWatcher()
    {
        if (_watcher != null) return;
        try
        {
            if (Directory.Exists(_modelsDirectory))
            {
                _watcher = new FileSystemWatcher(_modelsDirectory)
                {
                    IncludeSubdirectories = true,
                    NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite | NotifyFilters.Size
                };
                _watcher.Created += OnFileSystemEvent;
                _watcher.Changed += OnFileSystemEvent;
                _watcher.Deleted += OnFileSystemEvent;
                _watcher.Renamed += OnFileSystemEvent;
                _watcher.EnableRaisingEvents = true;
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Could not initialize FileSystemWatcher for karaoke models directory.");
        }
    }

    private void OnFileSystemEvent(object sender, FileSystemEventArgs e)
    {
        if (_disposed) return;
        _ = Task.Run(async () =>
        {
            await Task.Delay(100);
            if (_disposed) return;
            try { await ScanAsync(_cts.Token); }
            catch { }
        });
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        _ = Task.Run(() => ScanAsync(_cts.Token), CancellationToken.None);
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        if (!_disposed)
        {
            try { _cts.Cancel(); } catch (ObjectDisposedException) { }
        }
        return Task.CompletedTask;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try { _cts.Cancel(); } catch (ObjectDisposedException) { }
        _cts.Dispose();
        _watcher?.Dispose();
        _scanLock.Dispose();
    }
}
