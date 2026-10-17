using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading.Tasks;
using BanglaHost.App.Services;
using BanglaHost.Core;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.UI;

namespace BanglaHost.App.Views
{

/// <summary>One row in a website list.</summary>
public sealed class SiteRow
{
    public required string Name { get; init; }
    public required string Domain { get; init; }
    public required string Php { get; init; }
    public required string Root { get; init; }
    public required bool Secure { get; init; }
    public required bool Enabled { get; init; }
    public required string Server { get; init; }
    public bool NotSecure => !Secure;
    public string Url => (Secure ? "https://" : "http://") + Domain;
    public Uri? Uri
    {
        get
        {
            // Corrupt vhosts can yield an empty domain — x:Bind evaluates Uri during render,
            // and new("http://") throws UriFormatException taking the whole row down.
            try { return string.IsNullOrWhiteSpace(Domain) ? null : new Uri(Url, UriKind.Absolute); }
            catch { return null; }
        }
    }
    public string Badge => !string.IsNullOrEmpty(Php) && Php != "-" ? $"{Server} / php {Php}" : Server;
    public Brush DotBrush => new SolidColorBrush(Enabled ? Colors.SeaGreen : Colors.Gray);
}

/// <summary>Reusable website list: Show-count + search + per-site actions + pagination/jump.
/// Used on both the Dashboard and the Sites page. Raises <see cref="Changed"/> after any action
/// so the host re-pulls data and calls <see cref="SetData"/> again.</summary>
public sealed partial class SiteListControl : UserControl
{
    private static readonly Color Red = Color.FromArgb(255, 0xDC, 0x26, 0x26);

    private List<SiteRow> _all = new();
    private int _page = 1;
    private bool _ready;

    public event EventHandler? Changed;

    public SiteListControl() => InitializeComponent();

    /// <summary>Apply the configured default page size to the Show box. If the value isn't one of the
    /// standard options (e.g. 5), insert it so the list actually defaults to exactly that number.</summary>
    public void SetDefaultPageSize(int size)
    {
        if (size < 1) size = 1;
        var match = ShowBox.Items.OfType<ComboBoxItem>()
                          .FirstOrDefault(i => i.Content?.ToString() == size.ToString());
        if (match is null)
        {
            match = new ComboBoxItem { Content = size.ToString() };
            ShowBox.Items.Insert(0, match);   // custom value at the top, before the standard options
        }
        ShowBox.SelectedItem = match;
        _ready = true;
    }

    private int PageSize =>
        (ShowBox.SelectedItem as ComboBoxItem)?.Content?.ToString() is "All" ? int.MaxValue :
        int.TryParse((ShowBox.SelectedItem as ComboBoxItem)?.Content?.ToString(), out var n) ? n : 15;

    /// <summary>Replace the data; preserves the current search + page where possible.</summary>
    public void SetData(IEnumerable<SiteRow> sites)
    {
        if (!_ready) _ready = true;
        _all = sites.ToList();
        Render();
    }

    private List<SiteRow> Filtered()
    {
        var q = SearchBox.Text.Trim();
        return q.Length == 0
            ? _all
            : _all.Where(s => s.Name.Contains(q, StringComparison.OrdinalIgnoreCase)
                           || s.Domain.Contains(q, StringComparison.OrdinalIgnoreCase)).ToList();
    }

    private void Render()
    {
        var filtered = Filtered();
        var size = PageSize;
        var pages = Math.Max(1, (int)Math.Ceiling(filtered.Count / (double)size));
        if (_page > pages) _page = pages;
        if (_page < 1) _page = 1;

        var slice = size == int.MaxValue ? filtered : filtered.Skip((_page - 1) * size).Take(size).ToList();
        // only reassign when changed (avoid the 2s-tick flicker on the dashboard)
        var sig = string.Join(";", slice.Select(r => $"{r.Name}|{r.Domain}|{r.Enabled}|{r.Secure}|{r.Php}|{r.Server}")) + $"#{_page}/{pages}";
        if (sig != _lastSig) { List.ItemsSource = slice; _lastSig = sig; }

        Empty.Visibility = filtered.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        Pager.Visibility = pages > 1 ? Visibility.Visible : Visibility.Collapsed;
        PageLabel.Text = $"Page {_page} of {pages}";
        PrevBtn.IsEnabled = _page > 1;
        NextBtn.IsEnabled = _page < pages;
        JumpBox.Maximum = pages;
    }
    private string _lastSig = "";

    private void Show_Changed(object s, SelectionChangedEventArgs e) { _page = 1; if (_ready) Render(); }
    private void Search_Changed(object s, TextChangedEventArgs e) { _page = 1; Render(); }
    private void Prev_Click(object s, RoutedEventArgs e) { if (_page > 1) { _page--; Render(); } }
    private void Next_Click(object s, RoutedEventArgs e) { _page++; Render(); }
    private void Go_Click(object s, RoutedEventArgs e)
    {
        if (!double.IsNaN(JumpBox.Value) && JumpBox.Value >= 1) { _page = (int)JumpBox.Value; Render(); }
    }

    // ── helpers ──────────────────────────────────────────────────────────────────
    private new static string Tag(object s) => (s as FrameworkElement)?.Tag as string ?? "";
    private SiteRow? Row(string name) => _all.FirstOrDefault(r => r.Name == name);
    private static bool IsProxyRow(SiteRow r) =>
        string.IsNullOrWhiteSpace(r.Root) || r.Php == "-" ||
        r.Server is "proxy" or "node" or "python";
    private static void Launch(string t)
    {
        try
        {
            if (System.IO.Directory.Exists(t))
                using (var p = Process.Start("explorer.exe", $"\"{t}\"")) { }
            else
                using (var p = Process.Start(new ProcessStartInfo { FileName = t, UseShellExecute = true })) { }
        }
        catch { }
    }
    private Task Info(string title, string body)
    {
        var dlg = new ContentDialog { Title = title, Content = body, CloseButtonText = "OK", XamlRoot = this.XamlRoot };
        if (this.Content == null || this.XamlRoot == null) return Task.CompletedTask;
        return BanglaHost.App.Services.DialogQueue.ShowAsync(dlg);
    }

    private async Task Op(Action action)
    {
        Busy.IsActive = true;
        var err = await EngineHost.Instance.Run(action);
        Busy.IsActive = false;
        Changed?.Invoke(this, EventArgs.Empty);
        if (err is not null) await Info("Couldn't complete that", err);
    }

    // ── per-site actions ─────────────────────────────────────────────────────────
    private void Open_Click(object s, RoutedEventArgs e)   { if (Row(Tag(s)) is { } r) Launch(r.Url); }
    private void Folder_Click(object s, RoutedEventArgs e) { if (Row(Tag(s)) is { } r && r.Root.Length > 0) Launch(r.Root); }

    private async void Clone_Click(object s, RoutedEventArgs e)
    {
        try
        {
            var name = Tag(s);
            var box = new TextBox { PlaceholderText = "new site name (e.g. staging)", Width = 300, CornerRadius = new CornerRadius(8) };
            var dlg = new ContentDialog
            {
                Title = $"Clone '{name}'", Content = box,
                PrimaryButtonText = "Clone", CloseButtonText = "Cancel",
                XamlRoot = this.XamlRoot
            };
            if (await BanglaHost.App.Services.DialogQueue.ShowAsync(dlg) == ContentDialogResult.Primary)
            {
                var newName = box.Text.Trim();
                if (string.IsNullOrWhiteSpace(newName)) return;
                await Op(() => BanglaHost.Core.CloneService.CloneSite(name, newName, BanglaHost.Core.Config.Load(), EngineHost.Instance.Engine, s => EngineHost.Instance.Append(s)));
            }
        }
        catch (Exception ex) { BanglaHost.App.Services.CrashLogger.Log(ex, "AsyncVoidUI"); }
    }

    /// <summary>Open the site folder in the first code editor we can find (VS Code → Cursor → Sublime →
    /// Notepad++). Falls back to opening the folder in Explorer if none is installed.</summary>
    private async void CodeEditor_Click(object s, RoutedEventArgs e)
    {
        try
        {
        if (Row(Tag(s)) is not { } r || r.Root.Length == 0) return;
        var editor = FindEditor();
        if (editor is null)
        {
            Launch(r.Root);   // no editor — at least open the folder
            await Info("No code editor found", "Couldn't find VS Code, Cursor, Sublime Text or Notepad++. Opened the site folder instead — install one of those to use this.");
            return;
        }
        try { using var p = Process.Start(new ProcessStartInfo { FileName = editor, Arguments = $"\"{r.Root}\"", UseShellExecute = true }); }
        catch { Launch(r.Root); }
    } catch (OperationCanceledException) { }
    catch (Exception ex) { BanglaHost.App.Services.CrashLogger.Log(ex, "AsyncVoidUI"); }
    }

    /// <summary>
    /// Open a terminal at the site folder — Windows Terminal if present, else PowerShell, else cmd.
    /// No shell command strings: the directory is set via WorkingDirectory, PATH via the
    /// environment block, and every argument via ArgumentList — so a root like
    /// C:\Work\R&amp;D\site cannot become shell syntax (B12), and no executable is
    /// resolved through PATH (B11).
    /// </summary>
    private void Terminal_Click(object s, RoutedEventArgs e)
    {
        if (Row(Tag(s)) is not { } r || r.Root.Length == 0) return;

        var paths = new System.Collections.Generic.List<string> { Paths.Bin };

        if (Tools.NodeBinDir() is { } nodeDir) paths.Add(nodeDir);
        if (Tools.PhpExe(r.Php) is { } phpExe) paths.Add(System.IO.Path.GetDirectoryName(phpExe)!);
        if (Tools.MysqlClientExe() is { } mysqlExe) paths.Add(System.IO.Path.GetDirectoryName(mysqlExe)!);

        var pathAdd = string.Join(";", paths) + ";";

        var wt = BanglaHost.Core.SystemExe.WindowsTerminal();
        if (wt is not null)
        {
            try
            {
                var psi = new ProcessStartInfo
                {
                    FileName = wt, WorkingDirectory = r.Root, UseShellExecute = false,
                };
                psi.ArgumentList.Add("-d"); psi.ArgumentList.Add(r.Root);
                psi.Environment["PATH"] = pathAdd + (Environment.GetEnvironmentVariable("PATH") ?? "");
                using var p = Process.Start(psi);
                return;
            }
            catch { }
        }
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = BanglaHost.Core.SystemExe.PowerShell, WorkingDirectory = r.Root, UseShellExecute = false,
            };
            psi.ArgumentList.Add("-NoExit");
            psi.Environment["PATH"] = pathAdd + (Environment.GetEnvironmentVariable("PATH") ?? "");
            using var p = Process.Start(psi);
            return;
        }
        catch { }
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = BanglaHost.Core.SystemExe.Cmd, WorkingDirectory = r.Root, UseShellExecute = false,
            };
            psi.ArgumentList.Add("/K");
            psi.Environment["PATH"] = pathAdd + (Environment.GetEnvironmentVariable("PATH") ?? "");
            using var p = Process.Start(psi);
        }
        catch { }
    }

    private static string Env(string v) => Environment.GetEnvironmentVariable(v) ?? "";

    /// <summary>Locate an installed code editor (known install paths first, then PATH).</summary>
    private static string? FindEditor()
    {
        var candidates = new (string[] paths, string[] cmds)[]
        {
            (new[] { System.IO.Path.Combine(Env("LOCALAPPDATA"), "Programs", "Microsoft VS Code", "Code.exe"),
                     System.IO.Path.Combine(Env("ProgramFiles"),  "Microsoft VS Code", "Code.exe") },          new[] { "code.cmd", "code.exe" }),
            (new[] { System.IO.Path.Combine(Env("LOCALAPPDATA"), "Programs", "cursor", "Cursor.exe") },         new[] { "cursor.cmd", "cursor.exe" }),
            (new[] { System.IO.Path.Combine(Env("ProgramFiles"), "Sublime Text", "sublime_text.exe"),
                     System.IO.Path.Combine(Env("ProgramFiles"), "Sublime Text 3", "sublime_text.exe") },      new[] { "subl.exe" }),
            (new[] { System.IO.Path.Combine(Env("ProgramFiles"),      "Notepad++", "notepad++.exe"),
                     System.IO.Path.Combine(Env("ProgramFiles(x86)"), "Notepad++", "notepad++.exe") },         new[] { "notepad++.exe" }),
        };
        foreach (var (paths, cmds) in candidates)
        {
            foreach (var p in paths) if (p.Length > 0 && System.IO.File.Exists(p)) return p;
            foreach (var c in cmds) if (OnPath(c) is { } hit) return hit;
        }
        return null;
    }

    private static string? OnPath(string exe)
    {
        foreach (var dir in Env("PATH").Split(System.IO.Path.PathSeparator))
        {
            try { var p = System.IO.Path.Combine(dir.Trim(), exe); if (System.IO.File.Exists(p)) return p; } catch { }
        }
        return null;
    }
    private async void Logs_Click(object s, RoutedEventArgs e)
    {
        var p = System.IO.Path.Combine(Paths.Logs, $"{Tag(s)}-error.log");
        if (System.IO.File.Exists(p)) Launch(p);
        else await Info("No log yet", $"No error log for '{Tag(s)}' yet — logs appear here after the first request or error.");
    }

    private async void Tools_Click(object s, RoutedEventArgs e)
    {
        try
        {
        var name = Tag(s);
        if (Row(name) is not { } r) return;
        var root = r.Root;
        if (root.EndsWith("\\public") || root.EndsWith("/public")) root = System.IO.Path.GetDirectoryName(root);
        if (string.IsNullOrEmpty(root) || !System.IO.Directory.Exists(root)) return;

        bool isWp = System.IO.File.Exists(System.IO.Path.Combine(root, "wp-config.php"));
        bool isLaravel = System.IO.File.Exists(System.IO.Path.Combine(root, "artisan"));

        if (!isWp && !isLaravel)
        {
            var msg = new ContentDialog { Title = "Tools Unavailable", Content = "No WordPress (wp-config.php) or Laravel (artisan) detected in this site's root.", CloseButtonText = "OK", XamlRoot = this.XamlRoot };
            await BanglaHost.App.Services.DialogQueue.ShowAsync(msg);
            return;
        }

        var panel = new StackPanel { Spacing = 10 };
        var outputBox = new TextBox { IsReadOnly = true, AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, Height = 200, Margin = new Thickness(0, 10, 0, 0), FontFamily = new Microsoft.UI.Xaml.Media.FontFamily("Consolas") };
        
        async Task RunCmd(string title, string fileName, params string[] args)
        {
            outputBox.Text = $"Running {title}...\n";
            try
            {
                if (string.IsNullOrWhiteSpace(fileName)) { outputBox.Text += "\nError: PHP is not installed — install it from Services first."; return; }
                var psi = new System.Diagnostics.ProcessStartInfo { FileName = fileName, WorkingDirectory = root, UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
                foreach (var a in args) psi.ArgumentList.Add(a);
                using var p = System.Diagnostics.Process.Start(psi);
                if (p == null) { outputBox.Text += "\nError: could not start process."; return; }
                // Drain both pipes concurrently BEFORE waiting for exit — otherwise a chatty
                // child fills the 4KB pipe and deadlocks (WaitForExit + ReadToEnd pattern).
                var outTask = p.StandardOutput.ReadToEndAsync();
                var errTask = p.StandardError.ReadToEndAsync();
                var exited = await Task.Run(() => p.WaitForExit(120_000));
                if (!exited) { try { p.Kill(entireProcessTree: true); } catch { } outputBox.Text += "\nError: timed out after 120s (killed)."; return; }
                outputBox.Text += await outTask;
                var err = await errTask;
                if (!string.IsNullOrWhiteSpace(err)) outputBox.Text += "\n" + err;
            }
            catch (Exception ex) { outputBox.Text += $"\nError: {ex.Message}"; }
        }

        if (isWp)
        {
            var php = Tools.PhpExe(BanglaHost.Core.Config.Load().DefaultPhp);
            var wpCli = System.IO.Path.Combine(Paths.Bin, "wp-cli.phar");
            
            async Task EnsureWpCli()
            {
                if (!System.IO.File.Exists(wpCli))
                {
                    outputBox.Text = "Downloading WP-CLI...\n";
                    var psi = new System.Diagnostics.ProcessStartInfo { FileName = BanglaHost.Core.SystemExe.Curl, UseShellExecute = false, CreateNoWindow = true };
                    psi.ArgumentList.Add("-sL");
                    psi.ArgumentList.Add("https://raw.githubusercontent.com/wp-cli/builds/gh-pages/phar/wp-cli.phar");
                    psi.ArgumentList.Add("-o");
                    psi.ArgumentList.Add(wpCli);
                    using var p = System.Diagnostics.Process.Start(psi);
                    if (p is null) { outputBox.Text += "\nError: could not start curl."; return; }
                    await p.WaitForExitAsync();
                    outputBox.Text += "WP-CLI downloaded.\n\n";
                }
            }

            var btn1 = new Button { Content = "Clear Cache (wp cache flush)", HorizontalAlignment = HorizontalAlignment.Stretch };
            btn1.Click += async (_, _) => { await EnsureWpCli(); await RunCmd("WP Cache Flush", php!, wpCli, "cache", "flush"); };
            
            var btn2 = new Button { Content = "Update Plugins (wp plugin update --all)", HorizontalAlignment = HorizontalAlignment.Stretch };
            btn2.Click += async (_, _) => { await EnsureWpCli(); await RunCmd("WP Plugin Update", php!, wpCli, "plugin", "update", "--all"); };
            
            var btn3 = new Button { Content = "Search & Replace (interactive)", HorizontalAlignment = HorizontalAlignment.Stretch };
            btn3.Click += async (_, _) => { outputBox.Text = "For Search & Replace, please open a terminal using the context menu."; await System.Threading.Tasks.Task.CompletedTask; };

            panel.Children.Add(btn1); panel.Children.Add(btn2); panel.Children.Add(btn3);
        }
        else if (isLaravel)
        {
            var php = Tools.PhpExe(BanglaHost.Core.Config.Load().DefaultPhp);
            var artisan = System.IO.Path.Combine(root, "artisan");

            var btn1 = new Button { Content = "Optimize Clear (artisan optimize:clear)", HorizontalAlignment = HorizontalAlignment.Stretch };
            btn1.Click += async (_, _) => { await RunCmd("Optimize Clear", php!, artisan, "optimize:clear"); };
            
            var btn2 = new Button { Content = "Run Migrations (artisan migrate)", HorizontalAlignment = HorizontalAlignment.Stretch };
            btn2.Click += async (_, _) => { await RunCmd("Migrate", php!, artisan, "migrate", "--force"); };
            
            var btn3 = new Button { Content = "Cache Routes (artisan route:cache)", HorizontalAlignment = HorizontalAlignment.Stretch };
            btn3.Click += async (_, _) => { await RunCmd("Route Cache", php!, artisan, "route:cache"); };

            panel.Children.Add(btn1); panel.Children.Add(btn2); panel.Children.Add(btn3);
        }

        panel.Children.Add(outputBox);

        var dlg = new ContentDialog
        {
            Title = $"{name} - CLI Tools",
            Content = panel,
            CloseButtonText = "Close",
            XamlRoot = this.XamlRoot
        };
        await BanglaHost.App.Services.DialogQueue.ShowAsync(dlg);
        } catch (OperationCanceledException) { }
    catch (Exception ex) { BanglaHost.App.Services.CrashLogger.Log(ex, "AsyncVoidUI"); }
    }

    private async void Toggle_Click(object s, RoutedEventArgs e)
    {
        try
        {
        if (Row(Tag(s)) is { } r) await Op(() => EngineHost.Instance.Engine.SiteEnable(r.Name, !r.Enabled));
    } catch (OperationCanceledException) { }
    catch (Exception ex) { BanglaHost.App.Services.CrashLogger.Log(ex, "AsyncVoidUI"); }
    }

    private async void Secure_Click(object s, RoutedEventArgs e)
    {
        try
        {
        if ((s as FrameworkElement)?.Tag is string domain) await Op(() => EngineHost.Instance.Engine.Secure(domain));
    } catch (OperationCanceledException) { }
    catch (Exception ex) { BanglaHost.App.Services.CrashLogger.Log(ex, "AsyncVoidUI"); }
    }

    /// <summary>Reinstall SSL: drop the old cert and issue a completely fresh one (new key +
    /// serial) + full nginx restart. The one-click remedy when a site's HTTPS shows untrusted.</summary>
    private async void Resecure_Click(object s, RoutedEventArgs e)
    {
        try
        {
        if ((s as FrameworkElement)?.Tag is string domain) await Op(() => EngineHost.Instance.Engine.Resecure(domain));
    } catch (OperationCanceledException) { }
    catch (Exception ex) { BanglaHost.App.Services.CrashLogger.Log(ex, "AsyncVoidUI"); }
    }

    private async void Unsecure_Click(object s, RoutedEventArgs e)
    {
        try
        {
        if ((s as FrameworkElement)?.Tag is not string domain) return;
        var dlg = new ContentDialog
        {
            Title = "Remove SSL", Content = $"Remove HTTPS from {domain}? The site keeps working over http://.",
            PrimaryButtonText = "Remove", CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Close, XamlRoot = this.XamlRoot,
        };
        if (this.Content == null || this.XamlRoot == null) return;
        if (await BanglaHost.App.Services.DialogQueue.ShowAsync(dlg) == ContentDialogResult.Primary)
            await Op(() => EngineHost.Instance.Engine.Unsecure(domain));
    } catch (OperationCanceledException) { }
    catch (Exception ex) { BanglaHost.App.Services.CrashLogger.Log(ex, "AsyncVoidUI"); }
    }

    private async void Share_Click(object s, RoutedEventArgs e)
    {
        try
        {
        // Wrap the whole handler: async void handlers can crash the app if anything in the tunnel
        // start / dialog path throws (an existing report was "clicking Share crashes BanglaHost").
        try
        {
            var name = Tag(s);
            // Start the tunnel (if it isn't already live), showing the busy ring while cloudflared connects.
            // The FIRST share auto-downloads cloudflared (no command needed), so this can take a few extra
            // seconds; on failure we surface the engine's real output instead of a generic message.
            Busy.IsActive = true;
            var output = "";
            if (!BanglaHost.Core.Tunnel.Running(name))
                (_, output) = await EngineHost.Instance.RunCaptured(() => EngineHost.Instance.Engine.Tunnel("start", name));
            Busy.IsActive = false;

            var url = BanglaHost.Core.Tunnel.Url(name);
            if (url is null)
            {
                var detail = string.IsNullOrWhiteSpace(output)
                    ? "The tunnel didn't return a public URL. Check Logs, then try again."
                    : output.Trim();
                await Info("Couldn't share publicly", detail);
                return;
            }
            await ShowShareDialog(name, url);
        }
        catch (OperationCanceledException) { /* ignore */ }
        catch (Exception ex)
        {
            Busy.IsActive = false;
            try { await Info("Couldn't share publicly", ex.Message); } catch { }
        }
    } catch (OperationCanceledException) { }
    catch (Exception ex) { BanglaHost.App.Services.CrashLogger.Log(ex, "AsyncVoidUI"); }
    }

    /// <summary>"Share publicly" sheet: live status + copy + open-in-browser + stop sharing.</summary>
    private async Task ShowShareDialog(string name, string url)
    {
        if (this.XamlRoot is null) return;   // no live visual tree -> can't show a ContentDialog

        var green = new SolidColorBrush(Color.FromArgb(255, 0x16, 0xA3, 0x4A));

        var root = new StackPanel { Spacing = 14, MinWidth = 420 };
        root.Children.Add(new TextBlock
        {
            Text = "Cloudflare Tunnel gives this site a temporary public https address - no account or port-forwarding. The link works while sharing is on.",
            TextWrapping = TextWrapping.Wrap, Opacity = 0.8,
        });

        var live = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        live.Children.Add(new Microsoft.UI.Xaml.Shapes.Ellipse { Width = 9, Height = 9, Fill = green, VerticalAlignment = VerticalAlignment.Center });
        live.Children.Add(new TextBlock { Text = "Live - anyone with this link can reach your site.", Foreground = green, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold });
        root.Children.Add(live);

        var urlRow = new Grid { ColumnSpacing = 6 };
        urlRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        urlRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        urlRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var urlBox = new TextBox { Text = url, IsReadOnly = true, IsSpellCheckEnabled = false, VerticalAlignment = VerticalAlignment.Center };
        Grid.SetColumn(urlBox, 0);

        var copyBtn = new Button { Content = new TextBlock { Text = "Copy" }, VerticalAlignment = VerticalAlignment.Stretch };
        ToolTipService.SetToolTip(copyBtn, "Copy link");
        copyBtn.Click += async (_, _) =>
        {
            try
            {
                var dp = new Windows.ApplicationModel.DataTransfer.DataPackage();
                dp.SetText(url);
                Windows.ApplicationModel.DataTransfer.Clipboard.SetContent(dp);
            }
            catch { }
            try
            {
                if (copyBtn.Content is TextBlock tb)
                {
                    var old = tb.Text;
                    tb.Text = "Copied";
                    await Task.Delay(1200);
                    tb.Text = old;
                }
            }
            catch { }
        };
        Grid.SetColumn(copyBtn, 1);

        var openBtn = new Button { Content = new TextBlock { Text = "Open" }, VerticalAlignment = VerticalAlignment.Stretch };
        ToolTipService.SetToolTip(openBtn, "Open in browser");
        openBtn.Click += (_, _) => Launch(url);
        Grid.SetColumn(openBtn, 2);

        urlRow.Children.Add(urlBox);
        urlRow.Children.Add(copyBtn);
        urlRow.Children.Add(openBtn);
        root.Children.Add(urlRow);

        // QR Code for instant mobile camera testing
        try
        {
            var qrUrl = $"https://api.qrserver.com/v1/create-qr-code/?size=160x160&data={Uri.EscapeDataString(url)}";
            var qrPanel = new StackPanel { Spacing = 6, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 10, 0, 0) };
            qrPanel.Children.Add(new TextBlock
            {
                Text = "📱 Scan with phone camera to test live on mobile:",
                FontSize = 12, Opacity = 0.8, HorizontalAlignment = HorizontalAlignment.Center
            });
            var qrImg = new Image
            {
                Source = new Microsoft.UI.Xaml.Media.Imaging.BitmapImage(new Uri(qrUrl)),
                Width = 140, Height = 140, HorizontalAlignment = HorizontalAlignment.Center
            };
            qrPanel.Children.Add(qrImg);
            root.Children.Add(qrPanel);
        }
        catch { }

        var dlg = new ContentDialog
        {
            Title = "Share \"" + name + "\" publicly",
            Content = root,
            PrimaryButtonText = "Stop sharing",
            CloseButtonText = "Close",
            DefaultButton = ContentDialogButton.Close,
            XamlRoot = this.XamlRoot,
        };
        if (this.Content == null || this.XamlRoot == null) return;
        if (await BanglaHost.App.Services.DialogQueue.ShowAsync(dlg) == ContentDialogResult.Primary)
        {
            Busy.IsActive = true;
            await EngineHost.Instance.Run(() => EngineHost.Instance.Engine.Tunnel("stop", name));
            Busy.IsActive = false;
            Changed?.Invoke(this, EventArgs.Empty);
        }
    }

    private async void SitePhpSettings_Click(object s, RoutedEventArgs e)
    {
        try
        {
            var name = Tag(s);
            if (Row(name) is not { } row || this.XamlRoot is null) return;
            var docRoot = row.Root;
            if (string.IsNullOrEmpty(docRoot) || !System.IO.Directory.Exists(docRoot))
            {
                await Info("Directory not found", $"Site directory '{docRoot}' does not exist.");
                return;
            }

            var current = BanglaHost.Core.Php.GetSitePhpSettings(docRoot);
            current.TryGetValue("upload_max_filesize", out var curUpload); curUpload ??= "64M";
            current.TryGetValue("post_max_size", out var curPost); curPost ??= "64M";
            current.TryGetValue("memory_limit", out var curMem); curMem ??= "512M";
            current.TryGetValue("max_execution_time", out var curTime); curTime ??= "300";
            current.TryGetValue("display_errors", out var curErrors); var errorsOn = curErrors?.Equals("On", StringComparison.OrdinalIgnoreCase) == true;

            var panel = new StackPanel { Spacing = 14, MinWidth = 380 };
            panel.Children.Add(new TextBlock
            {
                Text = $"Configure per-site PHP directives for '{name}'. Changes are saved to .user.ini and take effect instantly with zero downtime.",
                TextWrapping = TextWrapping.Wrap, Opacity = 0.8
            });

            var uploadBox = new ComboBox { Header = "Upload Max Filesize", HorizontalAlignment = HorizontalAlignment.Stretch, CornerRadius = new CornerRadius(8) };
            foreach (var opt in new[] { "32M", "64M", "128M", "256M", "512M", "1G", "2G" }) uploadBox.Items.Add(opt);
            uploadBox.SelectedItem = uploadBox.Items.Contains(curUpload) ? curUpload : "64M";
            panel.Children.Add(uploadBox);

            var memBox = new ComboBox { Header = "Memory Limit", HorizontalAlignment = HorizontalAlignment.Stretch, CornerRadius = new CornerRadius(8) };
            foreach (var opt in new[] { "128M", "256M", "512M", "1024M", "2048M" }) memBox.Items.Add(opt);
            memBox.SelectedItem = memBox.Items.Contains(curMem) ? curMem : "512M";
            panel.Children.Add(memBox);

            var timeBox = new ComboBox { Header = "Max Execution Time (seconds)", HorizontalAlignment = HorizontalAlignment.Stretch, CornerRadius = new CornerRadius(8) };
            foreach (var opt in new[] { "30", "60", "120", "300", "600", "1200" }) timeBox.Items.Add(opt);
            timeBox.SelectedItem = timeBox.Items.Contains(curTime) ? curTime : "300";
            panel.Children.Add(timeBox);

            var errToggle = new ToggleSwitch { Header = "Display Errors (debug mode)", IsOn = errorsOn };
            panel.Children.Add(errToggle);

            var optDialog = new ContentDialog
            {
                Title = $"PHP Settings — {name}",
                Content = panel,
                PrimaryButtonText = "Save settings",
                CloseButtonText = "Cancel",
                DefaultButton = ContentDialogButton.Primary,
                XamlRoot = this.XamlRoot
            };

            if (await BanglaHost.App.Services.DialogQueue.ShowAsync(optDialog) == ContentDialogResult.Primary)
            {
                var upload = uploadBox.SelectedItem?.ToString() ?? "64M";
                var mem = memBox.SelectedItem?.ToString() ?? "512M";
                var time = timeBox.SelectedItem?.ToString() ?? "300";
                var err = errToggle.IsOn ? "On" : "Off";

                var settings = new Dictionary<string, string>
                {
                    ["upload_max_filesize"] = upload,
                    ["post_max_size"] = upload,
                    ["memory_limit"] = mem,
                    ["max_execution_time"] = time,
                    ["display_errors"] = err
                };

                BanglaHost.Core.Php.SaveSitePhpSettings(docRoot, settings);
                await Info("Settings Saved", $"Updated .user.ini for {name}. Changes apply immediately on the next page refresh.");
            }
        }
        catch (Exception ex) { BanglaHost.App.Services.CrashLogger.Log(ex, "SitePhpSettings"); }
    }

    private async void BackupSiteDb_Click(object s, RoutedEventArgs e)
    {
        try
        {
            var name = Tag(s);
            if (string.IsNullOrEmpty(name)) return;
            var defaultFile = $"{name}_backup_{DateTime.Now:yyyyMMdd_HHmmss}.sql.gz";
            var savePath = await Picker.SaveFileAsync(defaultFile, "sql.gz", "Compressed SQL Dump (*.sql.gz)", "*.sql.gz");
            if (string.IsNullOrEmpty(savePath)) return;

            Busy.IsActive = true;
            var err = await EngineHost.Instance.Run(() =>
            {
                BackupService.DumpDatabase(name, savePath, Config.Load());
            });
            Busy.IsActive = false;

            if (err is not null) await Info("Backup Failed", err);
            else await Info("Database Exported", $"Database for '{name}' was backed up to:\n{savePath}");
        }
        catch (Exception ex) { BanglaHost.App.Services.CrashLogger.Log(ex, "BackupSiteDb"); }
    }

    private async void RestoreSiteDb_Click(object s, RoutedEventArgs e)
    {
        try
        {
            var name = Tag(s);
            if (string.IsNullOrEmpty(name)) return;

            var filePath = await Picker.OpenFileAsync("SQL Dumps (*.sql, *.sql.gz)", "*.sql;*.sql.gz;*.gz");
            if (string.IsNullOrEmpty(filePath)) return;

            var confirm = new ContentDialog
            {
                Title = $"Restore database for '{name}'?",
                Content = $"This will import SQL from:\n{filePath}\n\nExisting tables in database '{name}' will be replaced. Proceed?",
                PrimaryButtonText = "Restore Now",
                CloseButtonText = "Cancel",
                DefaultButton = ContentDialogButton.Primary,
                XamlRoot = this.XamlRoot
            };
            if (await BanglaHost.App.Services.DialogQueue.ShowAsync(confirm) != ContentDialogResult.Primary) return;

            Busy.IsActive = true;
            var err = await EngineHost.Instance.Run(() =>
            {
                BackupService.RestoreDatabase(name, filePath, Config.Load());
            });
            Busy.IsActive = false;

            if (err is not null) await Info("Restore Failed", err);
            else await Info("Database Restored", $"Database for '{name}' successfully restored from {System.IO.Path.GetFileName(filePath)}!");
        }
        catch (Exception ex) { BanglaHost.App.Services.CrashLogger.Log(ex, "RestoreSiteDb"); }
    }

    private async void ChangePhp_Click(object s, RoutedEventArgs e)
    {
        try
        {
        var name = Tag(s);
        if (Row(name) is not { } row) return;
        if (IsProxyRow(row)) { await Info("Not applicable", $"'{name}' is a proxy/app site (no PHP) — PHP version doesn't apply."); return; }
        var combo = new ComboBox { Width = 140 };
        foreach (var v in BanglaHost.Core.Services.PhpVersions) combo.Items.Add(v);
        combo.SelectedIndex = 0;
        var dlg = new ContentDialog
        {
            Title = $"PHP version for {name}", Content = combo,
            PrimaryButtonText = "Apply", CloseButtonText = "Cancel", XamlRoot = this.XamlRoot,
        };
        if (this.Content == null || this.XamlRoot == null) return;
        if (await BanglaHost.App.Services.DialogQueue.ShowAsync(dlg) == ContentDialogResult.Primary && combo.SelectedItem is string ver)
            await Op(() => EngineHost.Instance.Engine.SitePhp(name, ver));
    } catch (OperationCanceledException) { }
    catch (Exception ex) { BanglaHost.App.Services.CrashLogger.Log(ex, "AsyncVoidUI"); }
    }

    private async void ChangeRoot_Click(object s, RoutedEventArgs e)
    {
        try
        {
        var name = Tag(s);
        if (Row(name) is { } row && IsProxyRow(row)) { await Info("Not applicable", $"'{name}' is a proxy/app site (no document root) — changing root doesn't apply."); return; }
        var path = await Picker.FolderAsync();
        if (string.IsNullOrEmpty(path)) return;
        await Op(() => EngineHost.Instance.Engine.SiteRoot(name, path));
    } catch (OperationCanceledException) { }
    catch (Exception ex) { BanglaHost.App.Services.CrashLogger.Log(ex, "AsyncVoidUI"); }
    }
    private async void Nginx_Click(object s, RoutedEventArgs e)
    {
        try { var n = Tag(s); if (Row(n) is { } row && IsProxyRow(row)) { await Info("Not applicable", $"'{n}' is a proxy/app site — switching server doesn't apply."); return; } await Op(() => EngineHost.Instance.Engine.SiteServer(n, "nginx")); }
        catch (OperationCanceledException) { }
        catch (Exception ex) { BanglaHost.App.Services.CrashLogger.Log(ex, "AsyncVoidUI"); }
    }
    private async void Apache_Click(object s, RoutedEventArgs e)
    {
        try { var n = Tag(s); if (Row(n) is { } row && IsProxyRow(row)) { await Info("Not applicable", $"'{n}' is a proxy/app site — switching server doesn't apply."); return; } await Op(() => EngineHost.Instance.Engine.SiteServer(n, "apache")); }
        catch (OperationCanceledException) { }
        catch (Exception ex) { BanglaHost.App.Services.CrashLogger.Log(ex, "AsyncVoidUI"); }
    }

    private async void Remove_Click(object s, RoutedEventArgs e)
    {
        try
        {
        var name = Tag(s);
        (string root, string db) t;
        try { t = EngineHost.Instance.Engine.SiteTargets(name); } catch { t = ("", name); }

        var warn = new TextBlock
        {
            TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 6, 0, 0),
            Foreground = new SolidColorBrush(Red), Visibility = Visibility.Collapsed,
            Text = $"Permanently deletes (cannot be undone):\n• Files:  {t.root}\n• Database:  {t.db}",
        };
        var purge = new CheckBox { Content = "Also delete the site files and drop its database" };
        purge.Checked   += (_, _) => warn.Visibility = Visibility.Visible;
        purge.Unchecked += (_, _) => warn.Visibility = Visibility.Collapsed;

        var panel = new StackPanel { Spacing = 6, MinWidth = 380 };
        panel.Children.Add(new TextBlock { TextWrapping = TextWrapping.Wrap, Text = $"Remove '{name}'? By default this removes only the site mapping and keeps your files and database." });
        panel.Children.Add(purge);
        panel.Children.Add(warn);

        var dlg = new ContentDialog
        {
            Title = "Remove site", Content = panel,
            PrimaryButtonText = "Remove", CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Close, XamlRoot = this.XamlRoot,
        };
        if (this.Content == null || this.XamlRoot == null) return;
        if (await BanglaHost.App.Services.DialogQueue.ShowAsync(dlg) != ContentDialogResult.Primary) return;
        var doPurge = purge.IsChecked == true;
        await Op(() => EngineHost.Instance.Engine.SiteRemove(name, doPurge, doPurge));
    } catch (OperationCanceledException) { }
    catch (Exception ex) { BanglaHost.App.Services.CrashLogger.Log(ex, "AsyncVoidUI"); }
    }
}

}
