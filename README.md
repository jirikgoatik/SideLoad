<img src="assets/worm_icon.svg" width="96" alt="SideLoad icon">

# SideLoad

A Windows app for installing .ipa files on an iPhone, similar to AltServer and SideStore. Written in C# and WPF (.NET 8). It comes with an iPhone companion app (SwiftUI) that can install and refresh apps on its own, or through the PC.

## Running it
Run `release\SideLoad.exe` (needs the .NET 8 Desktop Runtime). Data is stored in `%APPDATA%\SideLoad`, or in the folder named by the `SIDELOAD_DATA` environment variable.

To connect an iPhone, the Apple Mobile Device service must be running. It comes with the **Apple Devices** app or iTunes from the Microsoft Store, or SideLoad can install just the driver. When you first connect, tap “Trust” on the iPhone. On iOS 16 and later you also need to turn on Settings → Privacy & Security → Developer Mode.

## How it works
1. **Account**: either an Apple ID sign-in (GrandSlam SRP + 2FA, same as Xcode), or your own `.p12` + `.mobileprovision`.
2. **Anisette**: Apple wants a “machine identity”. A public anisette v3 server computes it, same as with SideStore. Since 20 Nov 2026 only servers with Mac ADI work (“kind 2” in the server list). The default is `https://new.ani.sidestore.io`.
3. SideLoad registers the device and creates a development certificate (machine name “SideLoad”), an App ID `<bundle>.<TEAMID>` and a provisioning profile.
4. **zsign** (`tools\zsign`, v1.1.3) signs the app. By default it strips app extensions and the Watch app.
5. **libimobiledevice** (NuGet `imobiledevice-net`) uploads the .ipa over AFC and installs it through installation_proxy.
6. Apps signed with a free Apple ID last 7 days. SideLoad refreshes them manually, or automatically while the iPhone is connected.

## iPhone app (`ios/`)
- Built by GitHub Actions (`.github/workflows/ios.yml`) as an unsigned `SideLoad-iOS.ipa` artifact.
- Install it with the PC app: SideLoad embeds the pairing file, your certificate and a link to the PC (port 51888, same Wi-Fi) into it.
- On the iPhone it signs apps with zsign and installs them through LocalDevVPN (App Store) and the idevice library, so no PC is needed. It can also ask the PC to refresh or install an app.
- LocalDevVPN has no URL scheme, so SideLoad can't switch it on by itself. When it's off, SideLoad shows how to turn it on and carries on once the tunnel is up. For one tap, make a Shortcuts shortcut named "Start LocalDevVPN" with LocalDevVPN's "Start LocalDevVPN" action and turn on "I made the shortcut" in that screen.

## Free Apple ID limits
3 active apps per device, 10 App IDs per 7 days and at most 2 development certificates. When certificates run out, SideLoad offers to revoke the old ones. Apps installed through AltStore/SideStore will then stop working.

## Testing
`SideLoad.exe --selftest` writes its result to `selftest.txt` in the data folder. It checks plist handling, the SRP math, token decryption, CSR creation, zsign, libimobiledevice, anisette provisioning and an Apple GSA request for a non-existent account.
`SideLoad.exe --snapshot <folder>` saves every UI page as a PNG.

## Advanced (settings.json)
`ClientInfo` / `ClientUserAgent` set how the client presents itself to Apple. The default is macOS 27. If Apple starts rejecting sign-ins, try another value or another server.
