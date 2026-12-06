using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;

namespace OmarchyArmInstaller;

public partial class MainWindow : Window
{
    readonly MainViewModel model;

    public MainWindow() : this(new MainViewModel(new Platform.DemoPlatform())) { }

    public MainWindow(MainViewModel model)
    {
        InitializeComponent();
        DataContext = this.model = model;
        Opened += async (_, _) =>
        {
            // As tall as the screen comfortably allows, so a step's results show
            // without scrolling where they can; the page scrolls where they can't.
            if (Screens.ScreenFromWindow(this) is { } screen)
                Height = Math.Clamp(screen.WorkingArea.Height / RenderScaling - 80, MinHeight, 760);

            // Demo only: start on a later step, for screenshots of each one.
            // OMARCHY_DEMO_MODE is install or report; STEP counts within it.
            var mode = model.IsDemo ? Environment.GetEnvironmentVariable("OMARCHY_DEMO_MODE") : null;
            if (mode is null)
            {
                // The start screen: read the computer, and go on if Linux knows it.
                await model.DetectAsync();
                return;
            }
            await model.StartAsync(mode == "report");
            // STEP=0 in the report: collect it and stay, as pressing the button does.
            if (model.IsReport && Environment.GetEnvironmentVariable("OMARCHY_DEMO_STEP") == "0")
            {
                await model.CollectAsync();
                ScrollToEndAfterLayout();
                return;
            }
            if (int.TryParse(Environment.GetEnvironmentVariable("OMARCHY_DEMO_STEP"), out var step) && step > 0)
            {
                if (Environment.GetEnvironmentVariable("OMARCHY_DEMO_IMAGE") is { } image) model.UseLocalImage(image);
                if (Enum.TryParse<MainViewModel.WindowsPlan>(Environment.GetEnvironmentVariable("OMARCHY_DEMO_PLAN"), out var plan))
                    model.Plan = plan;
                if (model.IsReport) await model.CollectAsync();
                for (var i = 1; i < step; i++) { model.Step = i; await model.EnterAsync(); }
                model.Step = step;
                model.Error = null;
                await model.EnterAsync();
                // SCROLL=end: the step's end, for a screenshot of what runs past the window.
                if (Environment.GetEnvironmentVariable("OMARCHY_DEMO_SCROLL") == "end") ScrollToEndAfterLayout();
            }
            if (model.IsCreateStep && Environment.GetEnvironmentVariable("OMARCHY_DEMO_CREATE") == "1")
                await model.CreateAsync();
            if (model.IsCollectStep && Environment.GetEnvironmentVariable("OMARCHY_DEMO_CREATE") == "1")
                await model.CollectAsync();
        };
    }

    async void StartInstall(object? sender, RoutedEventArgs e) => await model.StartAsync(report: false);
    async void StartReport(object? sender, RoutedEventArgs e) => await model.StartAsync(report: true);
    async void SwitchToReport(object? sender, RoutedEventArgs e) => await model.SwitchToReportAsync();
    async void Collect(object? sender, RoutedEventArgs e)
    {
        await model.CollectAsync();
        ScrollToEndAfterLayout(); // the result sits below the progress lines
    }

    /// Scrolls the page to its end once the content just added is laid out.
    /// Straight away, the page's extent does not include it yet, and wrapped
    /// text can take another layout pass: so follow the extent as it grows,
    /// for a moment.
    void ScrollToEndAfterLayout()
    {
        void Grew(object? sender, ScrollChangedEventArgs e)
        {
            if (e.ExtentDelta.Y > 0) Page.ScrollToEnd();
        }
        Page.ScrollChanged += Grew;
        Avalonia.Threading.Dispatcher.UIThread.Post(() => Page.ScrollToEnd(), Avalonia.Threading.DispatcherPriority.Background);
        Avalonia.Threading.DispatcherTimer.RunOnce(() => Page.ScrollChanged -= Grew, TimeSpan.FromSeconds(1));
    }
    async void SendFirmware(object? sender, RoutedEventArgs e) => await model.SendFirmwareAsync();
    async void OpenReportForm(object? sender, RoutedEventArgs e) => await Launcher.LaunchUriAsync(new Uri(model.ReportIssueUrl));

    async void ShowReport(object? sender, RoutedEventArgs e)
    {
        if (OperatingSystem.IsWindows())
            System.Diagnostics.Process.Start("explorer.exe", $"/select,\"{model.ReportPath}\"");
        else
            await Launcher.LaunchDirectoryInfoAsync(new DirectoryInfo(Path.GetDirectoryName(model.ReportPath)!));
    }

    async void Next(object? sender, RoutedEventArgs e) => await model.NextAsync();
    async void Back(object? sender, RoutedEventArgs e) => await model.BackAsync();
    async void Download(object? sender, RoutedEventArgs e) => await model.DownloadAsync();
    async void Refresh(object? sender, RoutedEventArgs e) => await model.ListDisksAsync();
    async void Create(object? sender, RoutedEventArgs e) => await model.CreateAsync();
    void Cancel(object? sender, RoutedEventArgs e) => model.Cancel();
    void Close(object? sender, RoutedEventArgs e) => Close();

    async void OpenLog(object? sender, RoutedEventArgs e) => await Launcher.LaunchFileInfoAsync(new FileInfo(model.LogPath));

    async void ReportProblem(object? sender, RoutedEventArgs e) => await Launcher.LaunchUriAsync(new Uri(model.IssueUrl));

    async void ChooseIso(object? sender, RoutedEventArgs e)
    {
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Choose the Omarchy installer ISO",
            AllowMultiple = false,
            FileTypeFilter = [new FilePickerFileType("Installer image") { Patterns = ["*.iso"] }],
        });
        if (files.Count > 0 && files[0].TryGetLocalPath() is { } path) model.UseLocalImage(path);
    }

    void OpenDiskManagement(object? sender, RoutedEventArgs e) => model.OpenDiskManagement();
    async void CheckDisk(object? sender, RoutedEventArgs e) => await model.CheckDiskAsync();
    async void CheckWindows(object? sender, RoutedEventArgs e) => await model.CheckWindowsAsync();

    async void SaveKey(object? sender, RoutedEventArgs e)
    {
        var file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = "Save the BitLocker recovery key",
            SuggestedFileName = "BitLocker recovery key.txt",
            DefaultExtension = "txt",
        });
        if (file is null) return;
        await using var stream = await file.OpenWriteAsync();
        await using var writer = new StreamWriter(stream);
        await writer.WriteAsync(model.RecoveryKeyFileText);
    }
}
