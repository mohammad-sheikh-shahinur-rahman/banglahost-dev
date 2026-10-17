using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using BanglaHost.App.Services;
using BanglaHost.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Navigation;

namespace BanglaHost.App.Views;

public sealed partial class DatabaseExplorerPage : Page
{
    private string _currentDb = "";
    private readonly SemaphoreSlim _gate = new(1, 1);

    public DatabaseExplorerPage()
    {
        this.InitializeComponent();
    }

    protected override void OnNavigatedTo(NavigationEventArgs e)
        => BackgroundWork.Handler(LoadDatabasesAsync, "SqlStudio.LoadDatabases");

    /// <summary>
    /// Run SQL through the command-line client.
    ///
    /// The previous implementation wrote the SQL to a temp file and passed
    /// <c>… -t &lt; "C:\…\query.sql"</c> as the argument string. With <c>UseShellExecute = false</c>
    /// there is no shell to interpret <c>&lt;</c>: the client received three literal arguments —
    /// <c>-t</c>, <c>&lt;</c> and the path — so it treated <c>&lt;</c> as a database name and exited
    /// with an error. SQL Studio could never execute a single query. (It also left every temp file
    /// behind on the error path, and put the root password on the command line.)
    ///
    /// The SQL now goes in over stdin, which is what the redirect was trying to express.
    /// </summary>
    private static async Task<string> RunSqlAsync(string sql, string db = "", CancellationToken ct = default)
    {
        var engine = DbServer.ActiveEngine();
        if (engine is null) return "Database server is not running. Start MySQL/MariaDB first.";

        var exe = Tools.MysqlClientFor(engine);
        if (exe is null) return "MySQL client not found.";

        if (!string.IsNullOrEmpty(db))
        {
            try { MySqlAuthFile.ValidIdentifier(db, "database name"); }
            catch (Exception ex) { return ex.Message; }
        }

        var bin = Path.GetDirectoryName(exe)!;
        var pdir = Path.GetFullPath(Path.Combine(bin, "..", "lib", "plugin"));

        using var auth = MySqlAuthFile.Create("root", Config.Load().RootPassword, DbServer.Port);
        var args = MySqlAuthFile.Apply(auth, "root", DbServer.Port);
        if (Directory.Exists(pdir)) args.Add($"--plugin-dir={pdir}");
        args.Add("-t");                                  // ASCII table output, which the parsers below expect
        if (!string.IsNullOrEmpty(db)) args.Add(db);

        try
        {
            var res = await ProcRunner.RunAsync(
                exe, args, workingDir: bin, timeoutMs: 120_000,
                stdin: sql.EndsWith(";") ? sql + "\n" : sql + ";\n", ct: ct).ConfigureAwait(false);

            if (res.TimedOut) return "Error:\nQuery timed out after 120 seconds and was cancelled.";
            if (res.ExitCode == 0) return res.StdOut;
            var err = string.Join('\n', res.StdErr.Split('\n').Where(l => !l.Contains("ssl-verify-server-cert")));
            return $"Error:\n{err.Trim()}";
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            return ex.Message;
        }
    }

    private async Task LoadDatabasesAsync()
    {
        var outText = await RunSqlAsync("SHOW DATABASES;");
        var dbs = ParseSingleColumn(outText, header: "Database");
        DbList.ItemsSource = dbs;
    }

    /// <summary>Strip the client's ASCII table borders and header row.</summary>
    private static List<string> ParseSingleColumn(string outText, string header)
    {
        var lines = outText.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
        var items = new List<string>();
        foreach (var l in lines)
        {
            if (l.StartsWith("+--") || l.Contains("+----")) continue;
            var v = l.Replace("|", "").Trim();
            if (v.Length == 0) continue;
            if (string.Equals(v, header, StringComparison.OrdinalIgnoreCase)) continue;
            if (v.StartsWith("Tables_in_", StringComparison.OrdinalIgnoreCase)) continue;
            items.Add(v);
        }
        return items;
    }

    private void DbList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (DbList.SelectedItem is not string db) return;
        _currentDb = db;
        BackgroundWork.Handler(async () =>
        {
            var outText = await RunSqlAsync("SHOW TABLES;", db);
            TableList.ItemsSource = ParseSingleColumn(outText, header: $"Tables_in_{db}");
            ResultBox.Text = "";
            QueryBox.Text = "";
        }, "SqlStudio.LoadTables");
    }

    private void TableList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (TableList.SelectedItem is string tbl)
        {
            // Backtick-quoting alone does not make a name safe; a backtick inside it closes the
            // quote. The name came from SHOW TABLES, but validate anyway — it costs nothing.
            try { MySqlAuthFile.ValidIdentifier(tbl, "table name"); }
            catch (Exception ex) { ResultBox.Text = ex.Message; return; }

            QueryBox.Text = $"SELECT * FROM `{tbl}` LIMIT 100;";
            Execute_Click(this, new RoutedEventArgs());
        }
    }

    private void Execute_Click(object sender, RoutedEventArgs e)
    {
        var sql = QueryBox.Text.Trim();
        if (string.IsNullOrEmpty(sql)) return;

        BackgroundWork.Handler(async () =>
        {
            // One query at a time: the old code ran RunSql synchronously on the UI thread, so a slow
            // query froze the window; making it async means a user can now queue several by
            // double-clicking, and the last writer would win at random.
            if (!await _gate.WaitAsync(0)) { ResultBox.Text = "A query is already running…"; return; }
            try
            {
                ExecuteBtnSetEnabled(false);
                ResultBox.Text = "Running…";
                ResultBox.Text = await RunSqlAsync(sql, _currentDb);
            }
            finally
            {
                ExecuteBtnSetEnabled(true);
                _gate.Release();
            }
        }, "SqlStudio.Execute");
    }

    private void ExecuteBtnSetEnabled(bool on)
    {
        if (this.FindName("ExecuteBtn") is Button b) b.IsEnabled = on;
    }

    private async void ExportDb_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (string.IsNullOrEmpty(_currentDb))
            {
                if (this.XamlRoot != null)
                    await DialogQueue.ShowAsync(new ContentDialog { Title = "No Database Selected", Content = "Please click a database in the list first.", CloseButtonText = "OK", XamlRoot = this.XamlRoot });
                return;
            }

            var defaultName = $"{_currentDb}_{DateTime.Now:yyyyMMdd_HHmmss}.sql.gz";
            var savePath = await Picker.SaveFileAsync(defaultName, "sql.gz", "Compressed SQL Dump (*.sql.gz)", "*.sql.gz");
            if (string.IsNullOrEmpty(savePath)) return;

            ResultBox.Text = $"Exporting database '{_currentDb}' to {savePath}…";
            var err = await EngineHost.Instance.Run(() =>
            {
                BackupService.DumpDatabase(_currentDb, savePath, Config.Load());
            });

            if (err is not null)
            {
                ResultBox.Text = $"Export failed: {err}";
                if (this.XamlRoot != null)
                    await DialogQueue.ShowAsync(new ContentDialog { Title = "Export Failed", Content = err, CloseButtonText = "OK", XamlRoot = this.XamlRoot });
            }
            else
            {
                ResultBox.Text = $"Successfully exported '{_currentDb}' to {savePath}!";
                if (this.XamlRoot != null)
                    await DialogQueue.ShowAsync(new ContentDialog { Title = "Export Complete", Content = $"Database '{_currentDb}' saved to:\n{savePath}", CloseButtonText = "OK", XamlRoot = this.XamlRoot });
            }
        }
        catch (Exception ex) { BanglaHost.App.Services.CrashLogger.Log(ex, "ExportDb"); }
    }

    private async void ImportDb_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (string.IsNullOrEmpty(_currentDb))
            {
                if (this.XamlRoot != null)
                    await DialogQueue.ShowAsync(new ContentDialog { Title = "No Database Selected", Content = "Please click a database in the list first.", CloseButtonText = "OK", XamlRoot = this.XamlRoot });
                return;
            }

            var filePath = await Picker.OpenFileAsync("SQL Dumps (*.sql, *.sql.gz)", "*.sql;*.sql.gz;*.gz");
            if (string.IsNullOrEmpty(filePath)) return;

            var confirm = new ContentDialog
            {
                Title = $"Import into '{_currentDb}'?",
                Content = $"This will import SQL tables and data from:\n{filePath}\n\nExisting tables with the same names may be overwritten. Proceed?",
                PrimaryButtonText = "Import Now",
                CloseButtonText = "Cancel",
                DefaultButton = ContentDialogButton.Primary,
                XamlRoot = this.XamlRoot
            };
            if (await DialogQueue.ShowAsync(confirm) != ContentDialogResult.Primary) return;

            ResultBox.Text = $"Importing {Path.GetFileName(filePath)} into '{_currentDb}'…";
            var err = await EngineHost.Instance.Run(() =>
            {
                BackupService.RestoreDatabase(_currentDb, filePath, Config.Load());
            });

            if (err is not null)
            {
                ResultBox.Text = $"Import failed: {err}";
                if (this.XamlRoot != null)
                    await DialogQueue.ShowAsync(new ContentDialog { Title = "Import Failed", Content = err, CloseButtonText = "OK", XamlRoot = this.XamlRoot });
            }
            else
            {
                ResultBox.Text = $"Successfully imported {Path.GetFileName(filePath)} into '{_currentDb}'!";
                DbList_SelectionChanged(this, null!);
                if (this.XamlRoot != null)
                    await DialogQueue.ShowAsync(new ContentDialog { Title = "Import Complete", Content = $"Data successfully imported into '{_currentDb}'.", CloseButtonText = "OK", XamlRoot = this.XamlRoot });
            }
        }
        catch (Exception ex) { BanglaHost.App.Services.CrashLogger.Log(ex, "ImportDb"); }
    }

    private async void SyncRemote_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (string.IsNullOrEmpty(_currentDb))
            {
                if (this.XamlRoot != null)
                    await DialogQueue.ShowAsync(new ContentDialog { Title = "No Database Selected", Content = "Please click a local database in the list first to sync into.", CloseButtonText = "OK", XamlRoot = this.XamlRoot });
                return;
            }

            var hostBox = new TextBox { PlaceholderText = "remote host or IP (e.g. 198.51.100.1)", Width = 340, CornerRadius = new CornerRadius(8) };
            var portBox = new NumberBox { Value = 3306, Minimum = 1, Maximum = 65535, Width = 120, CornerRadius = new CornerRadius(8), SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Compact };
            var userBox = new TextBox { PlaceholderText = "remote DB username", Width = 340, CornerRadius = new CornerRadius(8) };
            var passBox = new PasswordBox { PlaceholderText = "remote DB password", Width = 340, CornerRadius = new CornerRadius(8) };
            var rdbBox  = new TextBox { Text = _currentDb, PlaceholderText = "remote database name", Width = 340, CornerRadius = new CornerRadius(8) };

            var panel = new StackPanel { Spacing = 8 };
            panel.Children.Add(new TextBlock { Text = $"Sync Remote to Local '{_currentDb}'", FontWeight = Microsoft.UI.Text.FontWeights.SemiBold });
            panel.Children.Add(new TextBlock { Text = "Host / Server IP", FontSize = 12, Opacity = 0.8 });
            panel.Children.Add(hostBox);
            panel.Children.Add(new TextBlock { Text = "Port", FontSize = 12, Opacity = 0.8 });
            panel.Children.Add(portBox);
            panel.Children.Add(new TextBlock { Text = "Remote User", FontSize = 12, Opacity = 0.8 });
            panel.Children.Add(userBox);
            panel.Children.Add(new TextBlock { Text = "Remote Password", FontSize = 12, Opacity = 0.8 });
            panel.Children.Add(passBox);
            panel.Children.Add(new TextBlock { Text = "Remote Database Name", FontSize = 12, Opacity = 0.8 });
            panel.Children.Add(rdbBox);

            var dlg = new ContentDialog
            {
                Title = "Remote Database Sync (cPanel / VPS)",
                Content = panel,
                PrimaryButtonText = "Start Sync",
                CloseButtonText = "Cancel",
                DefaultButton = ContentDialogButton.Primary,
                XamlRoot = this.XamlRoot
            };

            if (await DialogQueue.ShowAsync(dlg) == ContentDialogResult.Primary)
            {
                var rHost = hostBox.Text.Trim();
                var rPort = (int)portBox.Value;
                var rUser = userBox.Text.Trim();
                var rPass = passBox.Password;
                var rDb   = rdbBox.Text.Trim();

                if (string.IsNullOrEmpty(rHost) || string.IsNullOrEmpty(rUser) || string.IsNullOrEmpty(rDb))
                {
                    if (this.XamlRoot != null)
                        await DialogQueue.ShowAsync(new ContentDialog { Title = "Invalid Input", Content = "Host, User, and Remote Database name are required.", CloseButtonText = "OK", XamlRoot = this.XamlRoot });
                    return;
                }

                ResultBox.Text = $"Syncing from {rHost}:{rPort} database '{rDb}' into local '{_currentDb}'…";
                var err = await EngineHost.Instance.Run(() =>
                {
                    BackupService.SyncRemoteDatabaseAsync(rHost, rPort, rUser, rPass, rDb, _currentDb, Config.Load(), s => EngineHost.Instance.Append(s)).GetAwaiter().GetResult();
                });

                if (err is not null)
                {
                    ResultBox.Text = $"Remote sync failed: {err}";
                    if (this.XamlRoot != null)
                        await DialogQueue.ShowAsync(new ContentDialog { Title = "Sync Failed", Content = err, CloseButtonText = "OK", XamlRoot = this.XamlRoot });
                }
                else
                {
                    ResultBox.Text = $"Successfully synced remote '{rDb}' into local '{_currentDb}'!";
                    DbList_SelectionChanged(this, null!);
                    if (this.XamlRoot != null)
                        await DialogQueue.ShowAsync(new ContentDialog { Title = "Sync Complete \U0001F389", Content = $"Remote database '{rDb}' was successfully downloaded and imported into local '{_currentDb}'.", CloseButtonText = "OK", XamlRoot = this.XamlRoot });
                }
            }
        }
        catch (Exception ex) { BanglaHost.App.Services.CrashLogger.Log(ex, "SyncRemote"); }
    }
}
