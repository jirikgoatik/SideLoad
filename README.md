<img src="assets/worm_icon.svg" width="96" alt="SideLoad icon">

# SideLoad

Install apps (.ipa files) on your iPhone with a free Apple ID, similar to AltStore and SideStore.
There are two parts: an app for Windows and an app for the iPhone.

## Download
**[SideLoad for Windows (zip)](https://github.com/jirikgoatik/SideLoad/releases/download/windows-latest/SideLoad-Windows.zip)**. Unzip it and run `SideLoad.exe`. You need the [.NET 8 Desktop Runtime](https://dotnet.microsoft.com/download/dotnet/8.0).
You don't need to download the iPhone app separately: the Windows app installs it.

**Updates:** both apps check GitHub for a new version on their own. Windows: Settings → **Update now**. iPhone: Settings → **Update SideLoad**, no computer needed.

## Getting started
1. Connect your iPhone to the PC with a cable and tap **Trust** on the iPhone. If Windows doesn't see the iPhone, SideLoad offers to install just Apple's driver.
2. On the iPhone, turn on **Settings → Privacy & Security → Developer Mode** (iOS 16 and later).
3. In SideLoad, sign in with your Apple ID (two-factor code included). Your password goes only to Apple.
4. Drag an .ipa into the window. SideLoad signs it and installs it on the iPhone.
5. Click **Install SideLoad app** in the device card. Once it's on the iPhone, the button changes to **Update SideLoad app**.

## Refreshing apps (every 7 days)
With a free Apple ID, apps only work for 7 days, then they need refreshing. You can do it three ways:
- **On the PC:** with the iPhone connected (cable or the same Wi-Fi), click Refresh.
- **On the iPhone with the PC:** the Refresh button shows a computer icon when the PC can see the iPhone. The PC then does the refresh.
- **On the iPhone alone:** install [LocalDevVPN](https://apps.apple.com/app/id6755608044) from the App Store, turn it on, and tap Refresh. On iOS 26.4 and later, SideLoad first shows which two addresses to enter in LocalDevVPN, one time only.

The iPhone can refresh without a PC because the PC once sets up trust with it over the cable. That is why the SideLoad app has to be installed from the PC with a cable the first time.

## Free Apple ID limits
- At most 3 sideloaded apps on one device.
- At most 10 new apps per 7 days.
- At most 2 certificates. When they run out, SideLoad offers to revoke the old ones. Apps from AltStore/SideStore then stop working.

**More than 3 apps:** in the SideLoad iPhone app, open Settings → LiveContainer → Get LiveContainer, then Connect. When you choose an .ipa, pick "Add to LiveContainer". [LiveContainer](https://github.com/LiveContainer/LiveContainer) runs any number of apps inside itself and uses only 1 of the 3 slots. Some apps work less well inside it (for example notifications or widgets).

## How it works inside
- **Apple sign-in:** Xcode's protocol (GrandSlam SRP + 2FA). Apple's "machine identity" (anisette) comes from public SideStore servers. You can pick another one in Settings.
- **Signing:** [zsign](https://github.com/zhlynn/zsign). **Installing from the PC:** libimobiledevice.
- **iPhone app** (`ios/`, SwiftUI): built by GitHub Actions. On its own it signs with zsign and installs through [idevice](https://github.com/jkcoxson/idevice), using a RemotePairing tunnel through LocalDevVPN.
- **Trust for the iPhone:** `tools/rppair` creates a RemotePairing record over the cable, the same way [iloader](https://github.com/nab138/iloader) does for SideStore.
- The PC and the iPhone talk over the local network on port 51888.

## For developers
- Windows: `cd src` then `dotnet publish -c Release -o ..\release`.
- iPhone app: `.github/workflows/ios.yml`. Pairing tool: `.github/workflows/rppair.yml`.
- `SideLoad.exe --selftest` runs a self-check (result in `selftest.txt`).
- The `SIDELOAD_DATA` variable sets a different data folder (default `%APPDATA%\SideLoad`).
