using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using OmarchyArmInstaller.Core;
using OmarchyArmInstaller.Core.Hardware;
using OmarchyArmInstaller.Platform;

namespace OmarchyArmInstaller;

public sealed record Check(string Text, bool Ok, string Detail = "")
{
    public string Mark => Ok ? "\uf00c" : "\uf00d";
}

public sealed record StepItem(string Title, int Index, MainViewModel Owner)
{
    public bool IsCurrent => Owner.Step == Index;
    public bool IsDone => Owner.Step > Index;
    public string Mark => IsDone ? "\uf00c" : (Index + 1).ToString();
}

/// A line in a step's progress list: done, still going, or where it failed.
public sealed record LogLine(string Text, bool Ok, bool Failed = false)
{
    public bool Pending => !Ok && !Failed;
}

public sealed class MainViewModel : INotifyPropertyChanged
{
    public enum Steps { Start, Machine, Installer, Stick, Windows, Create, Done, Collect, Share }

    static readonly Dictionary<Steps, string> Titles = new()
    {
        [Steps.Start] = "What would you like to do?",
        [Steps.Machine] = "This computer",
        [Steps.Installer] = "Installer",
        [Steps.Stick] = "USB stick",
        [Steps.Windows] = "Windows",
        [Steps.Create] = "Create",
        [Steps.Done] = "Next steps",
        [Steps.Collect] = "Hardware report",
        [Steps.Share] = "Share it",
    };

    /// The two things the tool does, each its own run of steps.
    static readonly Steps[] InstallFlow = [Steps.Machine, Steps.Installer, Steps.Stick, Steps.Windows, Steps.Create, Steps.Done];
    static readonly Steps[] ReportFlow = [Steps.Collect, Steps.Share];

    readonly IPlatform platform;
    CancellationTokenSource? work;

    public MainViewModel(IPlatform platform)
    {
        this.platform = platform;
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    void Changed([CallerMemberName] string? name = null) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    void ChangedAll() => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(null));

    public bool IsDemo => platform.IsDemo;
    public ObservableCollection<StepItem> StepItems { get; } = [];

    Steps[] flow = [];
    Steps current = Steps.Start;
    public Steps Current
    {
        get => current;
        set
        {
            current = value;
            StepItems.Clear();
            for (var i = 0; i < flow.Length; i++) StepItems.Add(new StepItem(Titles[flow[i]], i, this));
            ChangedAll();
        }
    }

    /// The position in the chosen run of steps; -1 on the start screen.
    public int Step
    {
        get => Array.IndexOf(flow, current);
        set => Current = flow[value];
    }

    public bool IsStartStep => Current == Steps.Start;
    public bool IsMachineStep => Current == Steps.Machine;
    public bool IsInstallerStep => Current == Steps.Installer;
    public bool IsStickStep => Current == Steps.Stick;
    public bool IsWindowsStep => Current == Steps.Windows;
    public bool IsCreateStep => Current == Steps.Create;
    public bool IsDoneStep => Current == Steps.Done;
    public bool IsCollectStep => Current == Steps.Collect;
    public bool IsShareStep => Current == Steps.Share;
    public string StepTitle => IsStartStep ? StartTitle : Titles[Current];
    public bool IsReport => flow == ReportFlow;
    public string Subtitle => IsStartStep ? "for Windows on Arm laptops" : IsReport ? "hardware report" : "installer";

    public bool CanGoBack => !IsStartStep && !Busy && Current switch
    {
        Steps.Create => CreateLog.Count == 0 || HasError,
        Steps.Done => false,
        // A laptop Linux knows was sent straight here; there is no start screen behind it.
        Steps.Machine => Detected != Detection.Known,
        _ => true,
    };
    public bool CanGoNext => !Busy && Current switch
    {
        Steps.Machine => MachineOk,
        Steps.Installer => ImagePath is not null,
        Steps.Stick => SelectedDisk is not null,
        // Advice only: the stick may be for later, and Omarchy's installer
        // makes its own checks when it runs.
        Steps.Windows => true,
        Steps.Collect => Report is not null,
        _ => false,
    };
    public bool ShowNext => Current is not (Steps.Start or Steps.Create or Steps.Done or Steps.Share);
    public bool ShowClose => Current is Steps.Done or Steps.Share || NotArm;

    public async Task StartAsync(bool report)
    {
        flow = report ? ReportFlow : InstallFlow;
        Error = null;
        Step = 0;
        await EnterAsync();
    }

    bool busy;
    public bool Busy { get => busy; set { busy = value; ChangedAll(); } }

    string? error;
    public string? Error { get => error; set { error = value; Changed(); Changed(nameof(HasError)); } }
    public bool HasError => !string.IsNullOrEmpty(Error);

    // ---------- Looking at this computer ----------

    /// What opening the installer found out, which decides what the start
    /// screen is. A laptop Linux knows goes straight to making the stick; one
    /// it does not is told what that means and offered the report; when the
    /// computer could not be read, the person chooses.
    public enum Detection { Looking, Known, NoDeviceTree, NotArm, Failed }

    public Detection Detected { get; private set; } = Detection.Looking;
    public bool IsLooking => IsStartStep && Detected == Detection.Looking;
    public bool NoDeviceTree => IsStartStep && Detected == Detection.NoDeviceTree;
    public bool NotArm => IsStartStep && Detected == Detection.NotArm;
    public bool DetectFailed => IsStartStep && Detected == Detection.Failed;

    string StartTitle => Detected switch
    {
        Detection.Looking => "Looking at this computer",
        Detection.NoDeviceTree => "Linux doesn't know this computer yet",
        Detection.NotArm => "Not a Windows on Arm computer",
        _ => "What would you like to do?",
    };

    /// The list a laptop is recognised from goes stale with the installer.
    public string ModelsNote =>
        $"This installer ({Log.Version}) recognises the {Models.All.Count} models in systemd's list and Omarchy's kernel when it was released. " +
        $"A newer release may know more: github.com/{ImageSource.Repository}/releases.";

    public async Task DetectAsync()
    {
        Detected = Detection.Looking;
        await RunAsync(async ct =>
        {
            ProgressText = "Reading this computer";
            machine ??= await Task.Run(platform.GetMachine, ct);
            if (!machine.IsArm64) { Detected = Detection.NotArm; return; }
            await ReadMachineAsync(ct);
            Detected = Model is not null ? Detection.Known : Detection.NoDeviceTree;
        });
        if (HasError) Detected = Detection.Failed;
        Log.Info($"Start: {Detected}");
        if (Detected == Detection.Known) await StartAsync(report: false);
        else ChangedAll();
    }

    // ---------- This computer ----------

    public ObservableCollection<Check> MachineChecks { get; } = [];
    public bool MachineOk => MachineChecks.Count > 0 && MachineChecks.All(c => c.Ok);
    public bool MachineUnsupported { get; private set; }
    public string MachineName { get; private set; } = "";
    public string MachineNote { get; private set; } = "";
    public bool HasMachineNote => MachineNote.Length > 0;

    MachineInfo? machine;
    CollectedHardware? hardware;
    SmbiosIdentity? identity;
    public KnownModel? Model { get; private set; }

    /// Reads the computer once: SMBIOS, displays and devices, and from those
    /// the CHIDs that say whether Linux has a device tree for it. The start
    /// screen does this; the steps reuse it.
    async Task ReadMachineAsync(CancellationToken ct)
    {
        machine ??= await Task.Run(platform.GetMachine, ct);
        if (hardware is not null) return;
        var m = machine;
        hardware = await platform.Hardware.CollectAsync(new Progress<string>(t => { ProgressText = t; Changed(nameof(ProgressText)); }), ct);
        identity = hardware.Smbios is { Length: > 0 } table ? Smbios.Identity(Smbios.Parse(table)) : null;
        var panel = hardware.Displays.OrderByDescending(d => d.Internal).Select(d => Edid.PanelId(d.Edid)).FirstOrDefault();
        var chids = identity is null ? [] : Chid.Calculate(identity, panel);
        Model = Models.For(chids);
        MachineName = identity is null ? m.Model
            : string.Join(" ", new[] { identity.Manufacturer, identity.ProductName }.Where(x => !string.IsNullOrWhiteSpace(x)))
              + (identity.Sku is { } sku ? $"  ·  {sku}" : "");
        Log.Info($"Machine: {MachineName}, arm64 {m.IsArm64}, administrator {m.IsAdministrator}, " +
                 $"device tree {Model?.Compatible ?? "none"}, CHIDs {string.Join(" ", chids.Select(c => $"{c.Type}:{c.Value}"))}");
    }

    public async Task CheckMachineAsync()
    {
        MachineChecks.Clear();
        MachineNote = "";
        MachineUnsupported = false;
        await RunAsync(async ct =>
        {
            ProgressText = "Reading this computer";
            await ReadMachineAsync(ct);
            var m = machine!;

            MachineChecks.Add(new Check("Windows on Arm", m.IsArm64));
            MachineChecks.Add(new Check("Running as administrator", m.IsAdministrator,
                m.IsAdministrator ? "" : "Right-click the installer and choose Run as administrator"));
            var supported = Model is not null;
            MachineChecks.Add(new Check("Linux knows this model", supported,
                supported ? $"Device tree {Model!.Compatible}" : "No device tree for it yet"));
            MachineUnsupported = !supported;

            MachineNote = !supported
                ? "Omarchy cannot start on this model yet: Linux needs a device tree for it, written by hand. " +
                  "Share a hardware report, and the people who write them have what they need."
                : "Linux has a device tree for this model, so Omarchy's Snapdragon installer can start on it. Not every part may work yet.";
        });
    }

    public async Task SwitchToReportAsync() => await StartAsync(report: true);

    // ---------- Next steps ----------

    public string SecureBootText =>
        "Turn Secure Boot off in this computer's firmware settings (often F2 or Del as it starts, or Windows' Advanced startup > UEFI Firmware Settings).";
    public string FirmwareNote => BitLocker.Encrypted
        ? "C: is still encrypted. Before installing next to Windows, turn BitLocker off and let C: decrypt, or Omarchy's installer won't use the free space there. " +
          "On a laptop Omarchy has no firmware package for, the installer also can't copy the firmware out of an encrypted Windows."
        : "Omarchy's installer brings this computer's firmware; nothing else is needed.";
    public bool FirmwareNoteWarns => BitLocker.Encrypted;
    public string BootFromUsbText =>
        "Start from the stick: choose it in the firmware's boot menu (often F12 as it starts), or put it first in the boot order.";

    // ---------- Installer ----------

    ReleasedImage? release;
    bool releaseChecked;
    public string ReleaseText => release is not null ? $"{release.IsoName}  ·  {release.Size / 1e9:0.0} GB"
        : releaseChecked ? "No Snapdragon ISO found for Omarchy's latest release" : "Looking for Omarchy's latest Snapdragon ISO…";
    public bool CanDownload => release is not null && !Busy;
    public string? ImagePath { get; private set; }
    public string ImageText => ImagePath is null ? "No ISO chosen yet" : $"Using {ImagePath}";

    double progress;
    public double Progress { get => progress; set { progress = value; Changed(); } }
    public string ProgressText { get; private set; } = "";

    public async Task FindReleaseAsync()
    {
        try
        {
            release = await ImageSource.FindLatestAsync(CancellationToken.None);
            if (release is null) Error = $"Omarchy's latest release has no Snapdragon ISO on {ImageSource.IsoHost} yet. Choose an ISO file instead.";
        }
        catch (Exception e)
        {
            Error = $"Could not find Omarchy's latest release ({e.Message}). Choose an ISO file instead.";
        }
        releaseChecked = true;
        ChangedAll();
    }

    public async Task DownloadAsync()
    {
        if (release is null) return;
        await RunAsync(async ct =>
        {
            Directory.CreateDirectory(platform.DownloadFolder);
            var path = Path.Combine(platform.DownloadFolder, release.IsoName);
            ProgressText = $"Downloading and checking {release.IsoName}";
            await ImageSource.DownloadAsync(release, path, new Progress<double>(p => Progress = p), ct);
            ImagePath = path;
        });
    }

    /// A chosen ISO that isn't named as Omarchy's Snapdragon ISO still gets
    /// written; this says what to expect.
    public bool ImageUnexpected => ImagePath is { } p && !ImageSource.IsSnapdragonIso(p);
    public string ImageWarning =>
        "This isn't named like Omarchy's Snapdragon ISO (omarchy-<version>-snapdragon.iso). " +
        "Other images, such as Omarchy's x86 or plain aarch64 ISO, may not start on this laptop. It will be written as it is.";

    public void UseLocalImage(string path)
    {
        Log.Info($"Image: {path} ({new FileInfo(path).Length} bytes){(ImageSource.IsSnapdragonIso(path) ? "" : ", not named as a Snapdragon ISO")}");
        ImagePath = path;
        Error = null;
        ChangedAll();
    }

    // ---------- USB stick ----------

    public ObservableCollection<UsbDisk> Disks { get; } = [];
    UsbDisk? selectedDisk;
    public UsbDisk? SelectedDisk { get => selectedDisk; set { selectedDisk = value; ChangedAll(); } }
    public bool NoDisks => Disks.Count == 0;

    /// The smallest stick the image fits on: the image itself, as nothing
    /// else goes on the stick. 8 GB until one is chosen.
    long MinStickBytes => ImagePath is { } p && File.Exists(p) ? new FileInfo(p).Length : 7_680_000_000;
    /// The size sticks are sold in that holds it.
    public string MinStickText => $"{new[] { 8, 16, 32, 64, 128 }.FirstOrDefault(gb => gb * 0.96e9 >= MinStickBytes, 256)} GB";
    public string StickPrompt => $"Plug in a USB stick of {MinStickText} or more. Everything on it will be erased.";
    public string NoStickText => $"No USB stick of {MinStickText} or more found.";

    public async Task ListDisksAsync()
    {
        try
        {
            var disks = await platform.ListUsbDisksAsync(CancellationToken.None);
            Disks.Clear();
            foreach (var d in disks.Where(d => d.Size >= MinStickBytes)) Disks.Add(d);
            if (SelectedDisk is not null && !Disks.Contains(SelectedDisk)) SelectedDisk = null;
            if (Disks.Count == 1) SelectedDisk = Disks[0];
            Log.Info($"USB sticks: {(disks.Count == 0 ? "none" : string.Join("; ", disks.Select(d => d.Description)))}");
        }
        catch (Exception e)
        {
            Fail("listing USB sticks", e);
        }
        ChangedAll();
    }

    // ---------- Windows ----------

    public enum WindowsPlan { Keep, Replace }

    WindowsPlan plan = WindowsPlan.Keep;
    public WindowsPlan Plan { get => plan; set { plan = value; ChangedAll(); } }
    public bool KeepWindows { get => Plan == WindowsPlan.Keep; set { if (value) Plan = WindowsPlan.Keep; } }
    public bool ReplaceWindows { get => Plan == WindowsPlan.Replace; set { if (value) Plan = WindowsPlan.Replace; } }
    /// Windows stays, so Secure Boot going off is something it will notice.
    public bool WindowsStays => Plan != WindowsPlan.Replace;

    public SystemPartition? Partition { get; private set; }
    /// Omarchy's installer wants this much unallocated space to install next to
    /// Windows. Only advice: where Omarchy goes is chosen in Omarchy's
    /// installer, which may be another drive.
    const double MinFree = 20e9;
    public bool DiskFreeLow => Partition is null || Partition.DiskFree < MinFree;
    public string DiskFreeText => Partition is null ? "Reading this computer's disk…" : Partition.DiskFree >= MinFree
        ? $"{Partition.DiskFree / 1e9:0} GB of unallocated space next to Windows: enough for Omarchy."
        : Partition.DiskFree < 1e9
            ? "No unallocated space next to Windows yet. Omarchy needs at least 20 GB to go there."
            : $"Only {Partition.DiskFree / 1e9:0} GB of unallocated space next to Windows. Omarchy needs at least 20 GB to go there.";

    public BitLockerState BitLocker { get; private set; } = BitLockerState.None;
    public string ReplaceFirmwareNote => BitLocker.Encrypted
        ? "Omarchy installs this laptop's firmware from its own package. If Omarchy has no package for this model yet, the installer copies the firmware out of Windows' drivers before it erases the disk, which it can't do while BitLocker is on (see below)."
        : "Omarchy installs this laptop's firmware from its own package. If Omarchy has no package for this model yet, the installer copies the firmware out of Windows' drivers before it erases the disk.";
    public string BitLockerStatus => BitLocker.Conversion switch
    {
        BitLockerConversion.Decrypting => $"Windows is decrypting C: ({BitLocker.EncryptedPercent}% still encrypted). It goes on in the background; choose Check again when it is done.",
        BitLockerConversion.Encrypting => $"Windows is still encrypting C: ({BitLocker.EncryptedPercent}% so far). Turn BitLocker off to stop it and decrypt C:.",
        BitLockerConversion.Paused => $"C: is {BitLocker.EncryptedPercent}% encrypted, and Windows has paused converting it.",
        _ => "C: is encrypted with BitLocker.",
    };
    /// Saving the key matters while C: is encrypted, even with protection
    /// paused: it comes back after the paused starts.
    public bool ShowRecoveryKey => BitLocker.Encrypted && BitLocker.RecoveryKeys.Count > 0;
    public string RecoveryKeys => string.Join("\n", BitLocker.RecoveryKeys.Select(k => k.Password));

    public async Task CheckWindowsAsync()
    {
        try
        {
            await CheckDiskAsync();
            BitLocker = await platform.GetBitLockerAsync(CancellationToken.None);
            Log.Info($"BitLocker on C:: protection {(BitLocker.On ? "on" : "off")}, {BitLocker.EncryptedPercent}% encrypted ({BitLocker.Conversion}), {BitLocker.RecoveryKeys.Count} recovery key(s)");
        }
        catch (Exception e)
        {
            Fail("reading C: and BitLocker", e);
        }
        ChangedAll();
    }

    /// Reads the disk again, after the user has shrunk C: in Disk Management.
    public async Task CheckDiskAsync()
    {
        try
        {
            Partition = await platform.GetSystemPartitionAsync(CancellationToken.None);
            Log.Info($"C: {Partition.Size / 1e9:0.0} GB; {Partition.DiskFree / 1e9:0.0} GB unallocated on its disk");
        }
        catch (Exception e)
        {
            Fail("reading C: and its disk", e);
        }
        ChangedAll();
    }

    public void OpenDiskManagement()
    {
        Log.Info("Opening Disk Management");
        platform.OpenDiskManagement();
    }

    public string RecoveryKeyFileText =>
        "BitLocker recovery key for this computer's Windows (C:)\n" +
        $"Saved by the Omarchy Arm Installer on {DateTime.Now:yyyy-MM-dd HH:mm}\n\n" +
        string.Join("\n", BitLocker.RecoveryKeys.Select(k => $"Key ID {k.Id}\nRecovery key {k.Password}\n")) +
        "\nWindows asks for this if it starts after the firmware's security settings change.\n" +
        "Keep it somewhere other than this computer and the USB stick.\n";

    // ---------- Create ----------

    public ObservableCollection<LogLine> CreateLog { get; } = [];
    public string Summary => SelectedDisk is null ? "" :
        $"Erase {SelectedDisk.Description} and write {Path.GetFileName(ImagePath)} to it.\n" +
        (ImageUnexpected ? "It isn't named like Omarchy's Snapdragon ISO, so it may not start this laptop.\n" : "") +
        Plan switch
        {
            WindowsPlan.Keep => "Windows stays. Nothing else on this computer changes; in Omarchy's installer, choose the free space next to Windows or another drive." +
                (BitLocker.Encrypted ? "\nC: is still encrypted: Omarchy's installer won't use the free space next to Windows until BitLocker is off and C: has decrypted." : ""),
            _ => "Nothing else on this computer changes now; Omarchy's installer erases Windows' disk when you choose it there.",
        } +
        (WindowsStays && BitLocker.On ? "\nPause BitLocker for the next 3 starts, while Secure Boot is turned off and Omarchy is installed." : "");

    public async Task CreateAsync()
    {
        if (SelectedDisk is null || ImagePath is null) return;
        // Windows can renumber a stick that was unplugged and plugged back in.
        var chosen = SelectedDisk;
        UsbDisk? disk = null;
        try
        {
            disk = (await platform.ListUsbDisksAsync(CancellationToken.None))
                .FirstOrDefault(d => d.Serial == chosen.Serial && d.Size == chosen.Size);
        }
        catch (Exception e)
        {
            Fail("finding the USB stick again", e);
            return;
        }
        if (disk is null)
        {
            Error = "The USB stick is not plugged in any more. Plug it back in, wait a few seconds, go Back and choose Look again.";
            Log.Info($"Stick {chosen.Description} ({chosen.Serial}) not found before writing");
            return;
        }
        var image = ImagePath;
        CreateLog.Clear();
        await RunAsync(async ct =>
        {
            Log.Info($"Creating: disk {disk.Number} ({disk.Model}, {disk.Size} bytes), image {image}, plan {Plan}, BitLocker {(BitLocker.On ? "on" : "off")}");
            if (WindowsStays && BitLocker.On)
            {
                Note("Pausing BitLocker for 3 starts");
                await platform.SuspendBitLockerAsync(3, ct);
                Done("BitLocker paused for the next 3 starts");
            }

            Note($"Writing the installer to {disk.Model.Trim()}");
            ProgressText = "Writing and checking the stick";
            await platform.WriteImageAsync(image, disk, new Progress<double>(p => Progress = p), ct);
            Done("Installer written and read back intact");

            await platform.EjectAsync(disk, ct);
            Done("The stick is ready");
        });
        if (!HasError)
        {
            OfferFirmware();
            Current = Steps.Done;
        }
    }

    void Note(string text) => Lines.Add(new LogLine(text, false));

    /// The line that was under way when the work stopped no longer looks as if it still is.
    void MarkFailed()
    {
        if (Lines.Count > 0 && Lines[^1].Pending) Lines[^1] = Lines[^1] with { Failed = true };
    }

    void Done(string text)
    {
        if (Lines.Count > 0 && !Lines[^1].Ok) Lines[^1] = new LogLine(text, true);
        else Lines.Add(new LogLine(text, true));
    }

    /// Where Note and Done write: the list on the current step.
    ObservableCollection<LogLine> Lines => IsCollectStep ? ReportLog : CreateLog;

    // ---------- Hardware report ----------

    /// Where reports are sent, as issues with the zip attached.
    public const string ReportRepository = "turbineBMW/omarchy-hardware-reports";

    public ObservableCollection<LogLine> ReportLog { get; } = [];
    HardwareReport? report;
    public HardwareReport? Report { get => report; private set { report = value; ChangedAll(); } }
    public bool HasReport => Report is not null;
    public bool CanCollect => !Busy && Report is null;

    public string ReportFacts => Report is not { } r ? "" : string.Join("\n", new[]
    {
        r.Model,
        r.Identity.Sku is { } sku ? $"SKU {sku}" : null,
        r.Processor,
        r.Panel is { } panel ? $"Panel {panel}" : null,
        $"{r.Chids.Count} hardware IDs, {r.AcpiTables.Count} ACPI tables, {r.DeviceCount} devices" +
            (r.ProblemDevices > 0 ? $" ({r.ProblemDevices} without a driver)" : ""),
        $"{r.FirmwareFiles} firmware files in {r.FirmwarePackages} driver packages, listed by name and hash, and their {r.InfFiles} INF files",
        $"{r.RegistryKeys} registry keys: each device's settings and its driver's, the resources drivers were given, the processors and firmware" +
            (r.HasWindowsFacts ? ", and Windows' view of storage, battery, power states, displays and the driver store" : ""),
    }.Where(l => !string.IsNullOrWhiteSpace(l)));

    public string ReportLeftOut => Report is null ? "" : string.Join("\n", Report.Redactions.Select(r => $"\u00b7 {r}"));
    public string ReportProblems => Report is null ? "" : string.Join("\n", Report.Problems.Select(p => $"\u00b7 {p}"));
    public bool HasReportProblems => Report is { Problems.Count: > 0 };
    public string ReportPath => Report?.ZipPath ?? "";

    public async Task CollectAsync()
    {
        ReportLog.Clear();
        Report = null;
        await RunAsync(async ct =>
        {
            var status = new Progress<string>(text =>
            {
                if (ReportLog.Count > 0 && !ReportLog[^1].Ok) Done(ReportLog[^1].Text);
                Note(text);
            });
            var hardware = await platform.Hardware.CollectAsync(status, ct);
            this.hardware ??= hardware;
            Done(ReportLog.Count > 0 ? ReportLog[^1].Text : "Read the hardware");
            Note("Writing the report");
            var built = await Task.Run(() => ReportBuilder.Build(hardware, platform.DownloadFolder, Log.Version, null, ct), ct);
            Log.Info($"Report {built.Id}: {built.ZipPath}\n{built.Summary}");
            Done("Report saved");
            if (SendFirmwareWithReport)
            {
                OfferFirmware();
                if (OffersFirmware) await SendWithReportAsync(built.Identity, ct);
            }
            Report = built;
        });
    }

    /// A new issue on the reports repository with the form filled in from the
    /// report; the zip itself has to be dropped in by hand.
    public string ReportIssueUrl
    {
        get
        {
            if (Report is not { } r) return "";
            var id = r.Identity;
            var title = $"Hardware report: {r.Model}" + (id.Sku is { } sku ? $" ({sku})" : "");
            var fields = new Dictionary<string, string?>
            {
                ["template"] = "hardware-report.yml",
                ["title"] = title.Length > 120 ? title[..117] + "..." : title,
                ["manufacturer"] = id.Manufacturer,
                ["product"] = id.ProductName,
                ["sku"] = id.Sku,
                ["processor"] = r.Processor,
                ["panel"] = r.Panel,
                ["report"] = $"{r.Id} ({Path.GetFileName(r.ZipPath)})" + (FirmwareCode is { } code ? $", firmware sent as {code}" : ""),
                ["chids"] = string.Join("\n", r.Chids.Select(c => $"{c.Type,4} {c.Fields} {c.Value}")),
            };
            return $"https://github.com/{ReportRepository}/issues/new?" + string.Join("&", fields
                .Where(f => !string.IsNullOrWhiteSpace(f.Value))
                .Select(f => $"{f.Key}={Uri.EscapeDataString(f.Value!)}"));
        }
    }

    // ---------- Sending the firmware ----------

    /// The firmware in every driver package installed from outside Windows'
    /// own image, in use or not, for Are we ARM yet's private store. A report
    /// sends it along unless the box is cleared; Next steps offers it once the
    /// stick is made, and so does Share it when it wasn't sent.
    IReadOnlyList<FirmwarePackage> offered = [];
    public bool OffersFirmware => offered.Count > 0;
    public bool Sending { get; private set; }
    FirmwareDrop.Result? firmwareSent;
    public string? FirmwareCode => firmwareSent?.Code;
    public bool FirmwareSent => firmwareSent is not null;
    public bool CanSendFirmware => !Busy && !FirmwareSent && OffersFirmware;
    public bool ShowFirmware => OffersFirmware || FirmwareSent;
    public bool AskFirmware => OffersFirmware && !FirmwareSent;

    bool sendFirmwareWithReport = true;
    public bool SendFirmwareWithReport { get => sendFirmwareWithReport; set { sendFirmwareWithReport = value; Changed(); } }

    string? firmwareFailure;
    public string? FirmwareFailure { get => firmwareFailure; private set { firmwareFailure = value; Changed(); Changed(nameof(HasFirmwareFailure)); } }
    public bool HasFirmwareFailure => !string.IsNullOrEmpty(FirmwareFailure);

    public string FirmwareOffer =>
        $"Today Linux can only get the {offered.Sum(p => p.Found.Count)} firmware files in this computer's drivers " +
        $"({FirmwareDrop.Size(offered) / 1e6:0} MB) from Windows. Send them to Are we ARM yet, and they are used to ask the maker " +
        "to put them in linux-firmware, for everyone with this laptop. They stay private. Only its maintainer can read them, and they are never published.";

    public string FirmwareSentText => SentLine + (IsReport
        ? " The form includes the code."
        : " Thank you. Mention the code if you report how Omarchy runs here.");

    string SentLine => firmwareSent switch
    {
        { Sent: > 0 } r => $"Firmware files sent privately, as {r.Code}: {r.Sent} of the {r.Files} were new to Are we ARM yet.",
        { Known: true } r => $"These firmware files were sent before, as {r.Code}. Nothing has changed since, so nothing new was sent.",
        { } r => $"Firmware files listed privately, as {r.Code}. Are we ARM yet already had all {r.Files} of them.",
        null => "",
    };

    void OfferFirmware()
    {
        if (FirmwareSent) return;
        offered = FirmwareCollector.FindAll(platform.DriverStore, hardware?.Devices ?? [], platform.DriverPackages());
        Log.Info($"Firmware offered: {offered.Sum(p => p.Found.Count)} files in {offered.Count} packages");
        ChangedAll();
    }

    /// The demo sends nowhere, unless pointed at a test store.
    async Task<FirmwareDrop.Result> SendOfferedAsync(SmbiosIdentity? id, IProgress<(string Text, double Fraction)> progress, CancellationToken ct)
    {
        var count = offered.Sum(p => p.Found.Count);
        var result = platform.IsDemo && Environment.GetEnvironmentVariable("OMARCHY_FIRMWARE_DROP") is null
            ? new FirmwareDrop.Result("FW-DEMO", count, count, false)
            : await FirmwareDrop.SendAsync(offered, id, MachineName, progress, ct);
        Log.Info($"Firmware sent as {result.Code}: {result.Sent} of {result.Files} new{(result.Known ? ", sent before" : "")}");
        return result;
    }

    /// The last line of collecting a report. Failing here leaves the report
    /// whole, and Share it offers to try again.
    async Task SendWithReportAsync(SmbiosIdentity id, CancellationToken ct)
    {
        const string sending = "Sending the firmware files privately";
        Note(sending);
        var progress = new Progress<(string Text, double Fraction)>(p =>
        {
            if (ReportLog.Count > 0 && ReportLog[^1] is { Ok: false } last && last.Text.StartsWith(sending))
                ReportLog[^1] = new LogLine($"{sending} ({p.Fraction:P0})", false);
        });
        try
        {
            firmwareSent = await SendOfferedAsync(id, progress, ct);
            Done(SentLine);
        }
        catch (Exception e)
        {
            Log.Error("sending the firmware with the report", e);
            ReportLog.RemoveAt(ReportLog.Count - 1);
            FirmwareFailure = e is OperationCanceledException ? "Sending the firmware files was stopped." : $"Sending the firmware files didn't work: {e.Message}";
        }
    }

    public async Task SendFirmwareAsync()
    {
        var id = Report?.Identity ?? identity;
        FirmwareFailure = null;
        Sending = true;
        try
        {
            await RunAsync(async ct =>
            {
                ProgressText = "Checking the firmware files";
                var progress = new Progress<(string Text, double Fraction)>(p =>
                {
                    ProgressText = p.Text;
                    Changed(nameof(ProgressText));
                    Progress = p.Fraction;
                });
                firmwareSent = await SendOfferedAsync(id, progress, ct);
            });
        }
        finally
        {
            Sending = false;
            ChangedAll();
        }
    }

    async Task RunAsync(Func<CancellationToken, Task> action)
    {
        work = new CancellationTokenSource();
        Error = null;
        Progress = 0;
        Busy = true;
        try
        {
            await action(work.Token);
        }
        catch (OperationCanceledException)
        {
            Error = "Stopped.";
            Log.Info("Stopped by the user");
            MarkFailed();
        }
        catch (Exception e)
        {
            Fail(StepTitle, e);
            MarkFailed();
        }
        finally
        {
            Busy = false;
            ProgressText = "";
            ChangedAll();
        }
    }

    public void Cancel() => work?.Cancel();

    // ---------- Errors ----------

    string failedStep = "";

    void Fail(string context, Exception e)
    {
        Log.Error(context, e);
        failedStep = StepTitle;
        Error = Explain(e);
    }

    /// Windows' wording for the failures a stick most often meets, put plainly.
    static string Explain(Exception e) => (e.HResult & 0xFFFF) switch
    {
        // ERROR_DEV_NOT_EXIST, ERROR_DEVICE_NOT_CONNECTED, ERROR_NO_SUCH_DEVICE
        55 or 1167 or 433 => "The USB stick was disconnected while it was being written. Plug it back in, wait a few seconds, " +
                             "go Back, choose Look again, and create it again.",
        // ERROR_INVALID_FUNCTION, ERROR_ACCESS_DENIED, ERROR_WRITE_PROTECT
        1 or 5 or 19 when e is IOException => $"Windows would not let the creator write to the stick ({e.Message.TrimEnd('.')}). " +
                             "Unplug it, plug it back in and try again. If it keeps failing, try another stick, and report it with the log.",
        _ => e.Message,
    };

    public string LogPath => Log.FilePath;

    /// A new issue on the repository, filled in with what the log says; the
    /// log file itself has to be attached by hand.
    public string IssueUrl
    {
        get
        {
            var machine = MachineName;
            var title = $"USB creator: {Error}";
            if (title.Length > 120) title = title[..117] + "...";
            var body =
                $"**What happened**\n{Error}\n\n" +
                $"**Step**: {failedStep}\n" +
                $"**Creator**: {Log.Version}\n" +
                $"**Machine**: {machine}\n\n" +
                "**Log**\nPlease attach the log file (drag it into this box):\n" +
                $"`{Log.FilePath}`\n";
            return $"https://github.com/{ImageSource.Repository}/issues/new?title={Uri.EscapeDataString(title)}&body={Uri.EscapeDataString(body)}";
        }
    }

    // ---------- Navigation ----------

    public async Task NextAsync()
    {
        Error = null;
        Step++;
        await EnterAsync();
    }

    public async Task BackAsync()
    {
        Error = null;
        if (Step > 0)
        {
            Step--;
        }
        else if (Detected == Detection.Known)
        {
            // The report was chosen from the stick's first step; go back there.
            await StartAsync(report: false);
        }
        else
        {
            flow = [];
            Current = Steps.Start;
        }
    }

    public async Task EnterAsync()
    {
        Log.Info($"Step: {StepTitle}");
        switch (Current)
        {
            case Steps.Machine: await CheckMachineAsync(); break;
            case Steps.Installer: if (release is null) await FindReleaseAsync(); break;
            case Steps.Stick: await ListDisksAsync(); break;
            case Steps.Windows: await CheckWindowsAsync(); break;
            case Steps.Done or Steps.Share: OfferFirmware(); break;
        }
    }
}
