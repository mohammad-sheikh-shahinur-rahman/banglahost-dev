using System;
using System.Collections.Concurrent;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace BanglaHost.Core;

/// <summary>
/// Laragon-style Auto Virtual Hosts:
/// Watches the www directory (SitesRoot). When a developer creates or extracts a new folder
/// (e.g. C:\BanglaHost\www\my-app), this service detects it, auto-discovers framework/public
/// root and PHP version, generates the virtual host configuration, secures it with SSL (mkcert),
/// maps the .test host, and notifies the UI.
/// </summary>
public static class AutoVirtualHostService
{
    private static FileSystemWatcher? _watcher;
    private static readonly ConcurrentDictionary<string, DateTime> _pending = new(StringComparer.OrdinalIgnoreCase);
    private static System.Threading.Timer? _debounceTimer;
    private static Action<string, string>? _notifyCreated;
    private static Engine? _engine;
    private static bool _running;

    public static void Start(Engine engine, Action<string, string>? notifyCreated = null)
    {
        if (_running) return;
        _engine = engine;
        _notifyCreated = notifyCreated;

        try
        {
            var cfg = Config.Load();
            var root = cfg.SitesRoot;
            if (!Directory.Exists(root)) Directory.CreateDirectory(root);

            _watcher = new FileSystemWatcher(root)
            {
                NotifyFilter = NotifyFilters.DirectoryName,
                IncludeSubdirectories = false,
                EnableRaisingEvents = true
            };

            _watcher.Created += OnDirectoryChanged;
            _watcher.Renamed += OnDirectoryRenamed;

            _debounceTimer = new System.Threading.Timer(ProcessPendingQueue, null, 2000, 2000);
            _running = true;

            // One-time startup scan to detect any unregistered folders in www
            Task.Run(() => ScanExisting(engine, notifyCreated));
        }
        catch { /* best-effort: permissions or invalid path */ }
    }

    public static void Stop()
    {
        _running = false;
        try { _watcher?.Dispose(); } catch { }
        try { _debounceTimer?.Dispose(); } catch { }
        _watcher = null;
        _debounceTimer = null;
    }

    private static void OnDirectoryChanged(object sender, FileSystemEventArgs e)
    {
        if (!Config.Load().AutoVirtualHosts) return;
        var name = Path.GetFileName(e.FullPath);
        if (IsValidSiteDirectoryName(name))
        {
            _pending[e.FullPath] = DateTime.UtcNow;
        }
    }

    private static void OnDirectoryRenamed(object sender, RenamedEventArgs e)
    {
        if (!Config.Load().AutoVirtualHosts) return;
        var name = Path.GetFileName(e.FullPath);
        if (IsValidSiteDirectoryName(name))
        {
            _pending[e.FullPath] = DateTime.UtcNow;
        }
    }

    private static bool IsValidSiteDirectoryName(string name)
    {
        if (string.IsNullOrWhiteSpace(name)) return false;
        if (name.StartsWith('.') || name.StartsWith('_')) return false;
        if (name.Equals("vendor", StringComparison.OrdinalIgnoreCase) ||
            name.Equals("node_modules", StringComparison.OrdinalIgnoreCase) ||
            name.Equals("lost+found", StringComparison.OrdinalIgnoreCase))
            return false;
        return true;
    }

    private static void ProcessPendingQueue(object? state)
    {
        if (!_running || _engine is null) return;
        var now = DateTime.UtcNow;
        var ready = _pending.Where(kvp => (now - kvp.Value).TotalMilliseconds >= 1500).ToList();

        foreach (var item in ready)
        {
            _pending.TryRemove(item.Key, out _);
            try
            {
                CreateVirtualHostForDirectory(item.Key, _engine, _notifyCreated);
            }
            catch { }
        }
    }

    /// <summary>
    /// Scans SitesRoot on startup to auto-register any existing directories that don't have a vhost yet.
    /// </summary>
    public static void ScanExisting(Engine engine, Action<string, string>? notify = null)
    {
        try
        {
            var cfg = Config.Load();
            if (!cfg.AutoVirtualHosts) return;
            var root = cfg.SitesRoot;
            if (!Directory.Exists(root)) return;

            var existingSites = engine.Sites()?.Select(s => s.Name).ToHashSet(StringComparer.OrdinalIgnoreCase)
                               ?? new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var dir in Directory.GetDirectories(root))
            {
                var name = Path.GetFileName(dir);
                if (!IsValidSiteDirectoryName(name)) continue;
                if (existingSites.Contains(name)) continue;

                CreateVirtualHostForDirectory(dir, engine, notify);
            }
        }
        catch { }
    }

    private static void CreateVirtualHostForDirectory(string dirPath, Engine engine, Action<string, string>? notify)
    {
        if (!Directory.Exists(dirPath)) return;
        var siteName = Path.GetFileName(dirPath);
        if (!IsValidSiteDirectoryName(siteName)) return;

        var cfg = Config.Load();
        var existing = engine.Sites();
        if (existing is not null && existing.Any(s => s.Name.Equals(siteName, StringComparison.OrdinalIgnoreCase)))
            return; // Already configured

        // Determine DocumentRoot: if /public exists (Laravel/Symfony/Slim), use it
        var docRoot = dirPath;
        var publicSub = Path.Combine(dirPath, "public");
        if (Directory.Exists(publicSub))
        {
            docRoot = publicSub;
        }

        // Auto-detect PHP version
        var php = ProjectDetector.DetectPhpVersion(dirPath);
        if (string.IsNullOrEmpty(php)) php = cfg.DefaultPhp;

        // Create Virtual Host
        engine.SiteAdd(siteName, php, docRoot, cfg.DefaultWeb);

        var domain = $"{siteName}.{cfg.Tld}";
        // Auto-secure with SSL (mkcert)
        try { engine.Secure(domain); } catch { }

        notify?.Invoke(siteName, domain);
    }
}
