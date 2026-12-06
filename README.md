# SideLoad

Windows aplikace pro instalaci .ipa do iPhonu, podobná AltServeru a SideStore. Napsaná v C# a WPF (.NET 8).

## Spuštění
`release\SideLoad.exe` (potřebuje .NET 8 Desktop Runtime). Data se ukládají do `%APPDATA%\SideLoad`, nebo do složky z proměnné prostředí `SIDELOAD_DATA`.

Pro připojení iPhonu musí běžet služba Apple Mobile Device. Dodává ji aplikace **Apple Devices** nebo iTunes z Microsoft Store. Při prvním připojení potvrď na iPhonu „Důvěřovat“. Na iOS 16 a novějším je navíc potřeba zapnout Nastavení → Soukromí a zabezpečení → Režim vývojáře.

## Jak to funguje
1. **Účet**: buď přihlášení Apple ID (GrandSlam SRP + 2FA, stejně jako Xcode), nebo vlastní `.p12` + `.mobileprovision`.
2. **Anisette**: Apple chce „identitu stroje“. Spočítá ji veřejný anisette v3 server, stejně jako v SideStore. Od 20. 11. 2026 fungují jen servery s Mac ADI (v seznamu serverů „kind 2“). Výchozí je `https://new.ani.sidestore.io`.
3. SideLoad zaregistruje zařízení a vytvoří vývojářský certifikát (jméno stroje „SideLoad“), App ID `<bundle>.<TEAMID>` a provisioning profil.
4. **zsign** (`tools\zsign`, v1.1.3) aplikaci podepíše. Ve výchozím nastavení odstraní rozšíření a aplikaci pro hodinky.
5. **libimobiledevice** (NuGet `imobiledevice-net`) nahraje .ipa přes AFC a nainstaluje ji přes installation_proxy.
6. Aplikace z bezplatného Apple ID platí 7 dní. SideLoad je obnoví ručně, nebo automaticky, když je iPhone připojený.

## Limity bezplatného Apple ID
3 aktivní aplikace na zařízení, 10 App ID za 7 dní a nejvýš 2 vývojářské certifikáty. Pokud certifikáty dojdou, SideLoad nabídne zrušit staré. Tím ale přestanou fungovat aplikace z AltStore/SideStore.

## Test
`SideLoad.exe --selftest` zapíše výsledek do `selftest.txt` v datové složce. Ověřuje plist, matematiku SRP, dešifrování tokenu, CSR, zsign, libimobiledevice, zřízení anisette a dotaz na Apple GSA s neexistujícím účtem.
`SideLoad.exe --snapshot <složka>` uloží všechny stránky UI jako PNG.

## Pokročilé (settings.json)
`ClientInfo` / `ClientUserAgent` určují, jak se klient představí Applu. Výchozí je macOS 27. Když Apple začne odmítat přihlášení, zkus jinou hodnotu nebo jiný server.
