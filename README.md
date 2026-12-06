# Omarchy Arm Installer

Makes an [Omarchy](https://omarchy.org) USB stick for a Snapdragon laptop from its own Windows, and collects what Linux developers need to support the laptops Omarchy can't start on yet.

Run `OmarchyArmInstaller.exe` in the laptop's Windows (as administrator). It reads the laptop first, and does one of two things:

- **Make an Omarchy USB stick**, when Linux has a device tree for the laptop. It recognises the laptop by its hardware IDs, downloads Omarchy's official Snapdragon ISO from [iso.omarchy.org](https://iso.omarchy.org), checks it against its published SHA-256, and writes it to a stick. It also gets Windows ready: Windows can stay next to Omarchy (you shrink C: in Disk Management, and the app checks the room) or make way for it. The firmware the laptop needs comes from Omarchy: the ISO carries a firmware package for each laptop Omarchy has one for, and the installer puts in this laptop's. Only for a laptop without a package does it copy the missing files out of Windows' drivers.
- **Share a hardware report**, when it doesn't: the app says so, and what a report does and doesn't buy. The report holds everything Windows and the firmware expose about the hardware: the ACPI and SMBIOS tables, hardware IDs, every device with all its properties, each device's and driver's registry settings and the resources drivers were given, the driver packages' INF files and a list of the firmware in them, and what Windows' tools say about storage, battery, power states, displays and the driver store, saved as a zip with serial numbers and other personal details taken out, and sent to [omarchy-hardware-reports](https://github.com/turbineBMW/omarchy-hardware-reports) through an issue form.

Either way, it offers to send the firmware files in Windows' drivers to [Are we ARM yet](https://arewearmyet.com), privately, so they can be put in linux-firmware and hosted for everyone with that laptop.

A laptop without a device tree can't start Linux at all, so the app makes no stick for it; the report is what helps get one written.

## Making the stick

**1. This computer.** The app checks that it's on Windows on Arm and running as administrator, names the laptop, and says whether Linux has a device tree for it. If you'd rather share a hardware report, the button is here.

**2. Installer.** Download Omarchy's Snapdragon ISO (`omarchy-<version>-snapdragon.iso`) from the newest release that has one, or choose an ISO you already have. A chosen file not named like the Snapdragon ISO gets a warning, and is still written.

**3. USB stick.** Pick a stick the ISO fits on; the app lists only those. Everything on it is erased.

**4. Windows.** The app writes only to the stick; where Omarchy goes is chosen later in Omarchy's installer. This step gets Windows ready: to install next to Windows on the same disk, shrink C: in Disk Management (the steps are on screen) and choose Check again, as Omarchy needs at least 20 GB of unallocated space there. Installing on another drive needs no room here.

When C: is encrypted with BitLocker, the app says what that means, and lets you carry on: the stick may be for later, and Omarchy's installer makes its own checks when it runs. While C: is encrypted, Omarchy's installer won't use the free space next to Windows (pausing BitLocker is not enough), and on a laptop Omarchy has no firmware package for, it can't copy the firmware out of Windows. The app says how to turn BitLocker off and checks again once C: has decrypted. It shows the recovery key to save, and if protection is on, pauses BitLocker for the next three starts, as turning Secure Boot off may otherwise ask for the key.

**5. Create.** The app erases the stick, writes the ISO and reads it back.

**6. Next steps.** How to turn off Secure Boot, boot from the stick, and pick the free space, another drive or the whole disk in Omarchy's installer. Next steps then offers to send the firmware files to [Are we ARM yet](https://arewearmyet.com)'s private store, with one click. Nothing there is published: the files are what it takes to ask the maker to put them in linux-firmware, so Linux gets them without Windows. It sends the firmware in every driver package Windows installed from outside its own image, so older versions an update left behind and drivers for hardware that isn't attached go too. Files go by SHA-256, so only the ones the store doesn't have yet are sent, and the store answers with a code like `FW-K7Q2M9XH4P`. Files over 95 MB go in 64 MB parts, up to 1 GB. Sending the same files again gets the same code back.

## Sharing a hardware report

**1. Hardware report.** The app explains what a report holds and what it leaves out. Collect the report reads it all and saves one zip. Unless you clear the box above the button, it then sends the firmware files in the drivers to Are we ARM yet's private store, as Next steps offers to above. The zip never holds the firmware, only its names and hashes.

![Hardware report](docs/screenshots/report-1-hardware-report.png)

![Collecting the report](docs/screenshots/report-2-collecting.png)

**2. Share it.** The zip is in Downloads, with a list of what was taken out of it. Open the form on GitHub (the model and its hardware IDs are filled in already), drag the zip in, add a link to the manufacturer's drivers if you know it, and submit. The form includes the firmware's code when it was sent; if it wasn't, Share it offers to send it.

![Share it](docs/screenshots/report-3-share-it.png)

## How a laptop is recognised

The app computes the laptop's CHIDs, the hardware IDs systemd-stub picks a device tree by, from its SMBIOS table and panel EDID. Then:

| The laptop | What the app does |
|---|---|
| Is in systemd's [hwids](https://github.com/systemd/systemd/tree/main/src/boot/hwids/aa64) or among the IDs [Omarchy's device tree package](https://github.com/omacom/omarchy-pkgs/tree/master/pkgbuilds/linux-omarchy-dtbs) adds (a device tree exists) | Makes the stick with Omarchy's Snapdragon ISO |
| Neither | Says it can't start Omarchy yet, explains the device tree, and offers the hardware report |
| Can't be read | Lets the user choose either |

`app/Assets/models.json` is systemd's list plus the hardware IDs Omarchy's device tree package installs for the trees it carries before systemd lists them; `bin/update-models` refreshes both.

## The stick

The stick is Omarchy's own Snapdragon ISO, unchanged: the app finds the newest stable release on [omacom/omarchy](https://github.com/omacom/omarchy/releases) that has one, downloads `omarchy-<version>-snapdragon.iso` from `iso.omarchy.org`, and checks it against the `.sha256` beside it. Omarchy's installer does the rest, including the firmware. The app adds nothing to the stick.

## Building

```sh
dotnet publish app -c Release -r win-arm64 --self-contained true -o out
```

To make a stick from Linux, write the ISO as [Omarchy's own instructions](https://github.com/omacom/omarchy-iso#readme) say.

Off Windows the app runs as a demo that writes nothing; `OMARCHY_DEMO_DMI`, `OMARCHY_DEMO_DRIVER_STORE`, `OMARCHY_DEMO_MODE` (install or report), `OMARCHY_DEMO_STEP` (0 in the report collects it and stays), `OMARCHY_DEMO_BITLOCKER=off` and `OMARCHY_DEMO_SCROLL=end` feed it, and the demo only sends firmware when `OMARCHY_FIRMWARE_DROP` points at a test store, such as `http://localhost:8787/api/firmware/` from Are we ARM yet's `wrangler dev`. Logs go to `%LOCALAPPDATA%\OmarchyArmInstaller\Logs`.
