using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using BlenderWorker;
using System.Globalization;

namespace BlenderWorkDistribution;

public sealed class MainWindow : Window
{
    private readonly TextBox scene = new() { IsReadOnly = true, Watermark = "Select a .blend file" };
    private readonly TextBox script = new() { IsReadOnly = true, Watermark = "Select a .i builder script" };
    private readonly TextBox output = new() { IsReadOnly = true, Watermark = "Select an output folder" };
    private readonly TextBox duration = new() { Text = "60", Width = 100, HorizontalAlignment = HorizontalAlignment.Left };
    private readonly TextBox startTime = new() { Text = "0", Width = 100, HorizontalAlignment = HorizontalAlignment.Left };
    private readonly ComboBox resolution = new()
    {
        ItemsSource = new[] { "Full HD (1920 × 1080)", "4K (3840 × 2160)" },
        SelectedIndex = 1, HorizontalAlignment = HorizontalAlignment.Left
    };
    private readonly CheckBox hdr = new() { Content = "HDR (16-bit OpenEXR; otherwise PNG)", IsChecked = true };
    private readonly Button start = new() { Content = "Start render" };
    private readonly TextBlock status = new() { TextWrapping = Avalonia.Media.TextWrapping.Wrap };
    private readonly ListBox workerList = new() { MinHeight = 120 };
    private readonly TextBox log = new() { IsReadOnly = true, AcceptsReturn = true, MinHeight = 110, TextWrapping = Avalonia.Media.TextWrapping.Wrap };
    private RenderServer? server;

    public MainWindow()
    {
        Title = "Blender Work Distribution";
        Width = 800;
        Height = 720;
        MinWidth = 540;
        MinHeight = 500;

        var chooseScene = new Button { Content = "Browse…" };
        var chooseScript = new Button { Content = "Browse…" };
        var chooseOutput = new Button { Content = "Browse…" };
        chooseScene.Click += async (_, _) => await PickFileAsync(scene, "Blender scene", "*.blend");
        chooseScript.Click += async (_, _) => await PickFileAsync(script, "Builder script", "*.i");
        chooseOutput.Click += async (_, _) => await PickOutputAsync();
        start.Click += async (_, _) => await StartRenderAsync();

        var body = new StackPanel
        {
            Margin = new Thickness(18),
            Spacing = 8,
            Children =
            {
                new TextBlock { Text = "Trusted isolated network only — connections are not authenticated or encrypted.", TextWrapping = Avalonia.Media.TextWrapping.Wrap },
                new TextBlock { Text = "Scene (.blend)" },
                Row(scene, chooseScene),
                new TextBlock { Text = "StreamlineBuilder script (.i)" },
                Row(script, chooseScript),
                new TextBlock { Text = "Output folder" },
                Row(output, chooseOutput),
                new TextBlock { Text = "Streamline start time in seconds" },
                startTime,
                new TextBlock { Text = "Duration in seconds (24 frames per second)" },
                duration,
                new TextBlock { Text = "Resolution" },
                resolution,
                hdr,
                start,
                status,
                new TextBlock { Text = "Connected workers" },
                workerList,
                new TextBlock { Text = "Activity" },
                log
            }
        };
        Content = new ScrollViewer { Content = body };

        try
        {
            server = new RenderServer(48760);
            server.Changed += UpdateStatus;
            server.Log += AddLog;
            server.Start();
            UpdateStatus();
        }
        catch (Exception e)
        {
            AddLog($"Cannot start server: {e.Message}");
            start.IsEnabled = false;
        }
        Closed += (_, _) => server?.Dispose();
    }

    private static Grid Row(Control input, Control button)
    {
        var row = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 8 };
        Grid.SetColumn(button, 1);
        row.Children.Add(input);
        row.Children.Add(button);
        return row;
    }

    private async Task PickFileAsync(TextBox target, string title, string pattern)
    {
        try
        {
            var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = title,
                AllowMultiple = false,
                FileTypeFilter = [new FilePickerFileType(title) { Patterns = [pattern] }]
            });
            if (files.Count > 0)
                target.Text = files[0].TryGetLocalPath() ?? throw new InvalidOperationException("Choose a local file.");
        }
        catch (Exception e) { AddLog($"File selection failed: {e.Message}"); }
    }

    private async Task PickOutputAsync()
    {
        try
        {
            var folders = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
            {
                Title = "Choose output folder",
                AllowMultiple = false
            });
            if (folders.Count > 0)
                output.Text = folders[0].TryGetLocalPath() ?? throw new InvalidOperationException("Choose a local folder.");
        }
        catch (Exception e) { AddLog($"Folder selection failed: {e.Message}"); }
    }

    private async Task StartRenderAsync()
    {
        if (server is null) return;
        if (!int.TryParse(duration.Text, out var seconds) || seconds is < 1 or > 43690)
        {
            AddLog("Enter a duration between 1 and 43690 whole seconds (Blender's frame limit).");
            return;
        }
        if (!double.TryParse(startTime.Text, NumberStyles.Float, CultureInfo.CurrentCulture, out var startSeconds) ||
            !double.IsFinite(startSeconds) || startSeconds < 0 || startSeconds > float.MaxValue)
        {
            AddLog("Enter a non-negative finite start time within Blender's float range.");
            return;
        }
        var scenePath = scene.Text ?? "";
        var scriptPath = script.Text ?? "";
        var outputPath = output.Text ?? "";
        if (resolution.SelectedIndex is not (0 or 1))
        {
            AddLog("Select a render resolution.");
            return;
        }
        var settings = resolution.SelectedIndex switch
        {
            0 => new RenderSettings(1920, 1080, hdr.IsChecked == true),
            _ => new RenderSettings(3840, 2160, hdr.IsChecked == true)
        };
        start.IsEnabled = false;
        try { await Task.Run(() => server.StartJob(scenePath, scriptPath, outputPath, seconds, settings, startSeconds)); }
        catch (Exception e) { AddLog($"Cannot start render: {e.Message}"); }
        finally { start.IsEnabled = true; }
    }

    private void UpdateStatus()
    {
        var current = server;
        if (current is null) return;
        var workers = current.Workers.Select(w => $"{w.Name}: {w.Status}").ToArray();
        var text = current.JobStatus;
        Dispatcher.UIThread.Post(() =>
        {
            workerList.ItemsSource = workers;
            status.Text = text;
        });
    }

    private void AddLog(string message) => Dispatcher.UIThread.Post(() =>
    {
        var entry = $"{DateTime.Now:T} {message}{Environment.NewLine}";
        log.Text = (log.Text ?? "") + entry;
    });
}
