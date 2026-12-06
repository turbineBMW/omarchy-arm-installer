namespace OmarchyArmInstaller.Platform;

public sealed record MachineInfo(string Model, string Sku, bool IsArm64, bool IsAdministrator);

public sealed record UsbDisk(int Number, string Model, long Size, string Serial)
{
    public string Description => $"{Model.Trim()}  ·  {Size / 1e9:0.#} GB  ·  disk {Number}";
}

/// BitLocker on C:. On is protection on: Windows asks for the recovery key
/// when the firmware's security settings change. Encrypted is any part of C:
/// still encrypted, paused or not, which Omarchy's installer can neither read
/// nor install next to; EncryptedPercent is how much, and Conversion says
/// whether Windows is encrypting or decrypting it now. Recovery keys are the
/// 48-digit numerical passwords.
public sealed record BitLockerState(bool On, bool Encrypted, int EncryptedPercent, BitLockerConversion Conversion,
    IReadOnlyList<(string Id, string Password)> RecoveryKeys)
{
    public static readonly BitLockerState None = new(false, false, 0, BitLockerConversion.Done, []);
}

/// What Windows is doing to the volume: GetConversionStatus's ConversionStatus,
/// folded to what the installer needs to say.
public enum BitLockerConversion { Done, Encrypting, Decrypting, Paused }

/// C: and the largest stretch of unallocated space on its disk, where Omarchy
/// installs next to Windows. The user makes that space in Disk Management.
public sealed record SystemPartition(long Size, long DiskFree);

/// Everything that touches the machine: real on Windows, simulated elsewhere
/// so the interface can be developed and checked on Linux.
public interface IPlatform
{
    bool IsDemo { get; }
    MachineInfo GetMachine();
    string DriverStore { get; }
    string DownloadFolder { get; }

    /// Reads what a hardware report is made from.
    Core.Hardware.IHardwareSource Hardware { get; }

    /// The driver store folder of every driver package installed from outside
    /// Windows' own image, whether a device uses it now or not.
    IReadOnlyList<string> DriverPackages();

    Task<IReadOnlyList<UsbDisk>> ListUsbDisksAsync(CancellationToken ct);
    Task<BitLockerState> GetBitLockerAsync(CancellationToken ct);
    Task<SystemPartition> GetSystemPartitionAsync(CancellationToken ct);

    /// Opens Windows' Disk Management, where the user shrinks C: for Omarchy.
    void OpenDiskManagement();

    /// Keeps BitLocker's keys in the clear for the next <reboots> starts, so
    /// turning Secure Boot off does not ask for the recovery key.
    Task SuspendBitLockerAsync(int reboots, CancellationToken ct);

    /// Erases the disk and writes the image to it sector by sector.
    Task WriteImageAsync(string image, UsbDisk disk, IProgress<double> progress, CancellationToken ct);

    Task EjectAsync(UsbDisk disk, CancellationToken ct);
}
