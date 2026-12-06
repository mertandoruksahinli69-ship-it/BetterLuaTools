<p align="center">
  <img width="1920" alt="lt" src="https://github.com/user-attachments/assets/658f539a-f4a9-4ad5-a3a2-6bb7aa6809bd" />

</p>

# BetterLuaTools

The current build is **1.1.4**. [GitHub releases](https://github.com/mertandoruksahinli69-ship-it/BetterLuaTools/releases)
provide the installer and portable build. `dist/BetterLuaTools-Setup-x64.exe`
automatically installs the application, .NET, offline WebView2 Runtime,
the verified native Steam engine and BetterPlugin v2.2. Steam's real CEF window
must remain responsive before integration is reported successful.

OpenSteamTool follows the official stable release channel (bundled 1.4.8).
For the Steam client build where that release was observed crashing, Setup selects
the verified BetterSteamTools v1.0.4 compatibility bundle. On other builds a failed
startup tries that bundle; a failed fallback restores the previous native files.
Both native packages include corresponding source and license.

Steam's internal SharedJSContext is excluded from injection. Plugin removal preserves
the native engine and game files and reports failed relaunches. The standalone
uninstaller removes the Steam plugin before removing the desktop app.

**Add via LuaTools** requires Discord sign-in for protected downloads. Guests are
directed to Settings instead of receiving a misleading connection error.
Personal Hubcap-key downloads remain independent. Setup does not sign in for you.
<p>
  <img align="right" height="250" src="https://github.com/user-attachments/assets/df083fb0-9be7-4690-9f0f-c8b0a73da881" />

  [Discord](https://discord.gg/luatools) • [Website](https://lua.tools) • [Git Mirror](https://git.lua.tools/luatools)
  
  A Windows desktop client for managing Steam manifest/lua configurations, built with WPF on .NET 8.
    
  LuaTools browses and installs manifest sources, edits `stplug-in` lua files (depot pinning,
  per-depot enable/disable), manages unlocker modes, and injects a companion plugin into Steam's
  store pages.
  
  It supports 29 languages. The upstream LuaTools application/plugin updater remains disabled.
  BetterLuaTools checks its own GitHub stable channel at startup and every six hours. Settings offers
  an explicit, SHA-256-verified installer update. Plugin installation and
  verification use the pinned embedded package, including when launched by Steam.
  <br><sub>Found a translation error? Tell us about it over on [Discord](https://discord.gg/luatools)</sub>
</p>

## Statistics
<div>
  <img src="https://img.shields.io/github/downloads/madoiscool/luatools/LuaTools-win-Setup.exe?displayAssetName=true&style=for-the-badge" />
  <img src="https://img.shields.io/github/downloads/madoiscool/luatools/LuaTools-win-Portable.zip?displayAssetName=true&style=for-the-badge" />
</div>

<a href="https://www.star-history.com/?repos=madoiscool%2Fluatools&type=date&legend=top-left">
 <picture>
   <source media="(prefers-color-scheme: dark)" srcset="https://api.star-history.com/chart?repos=madoiscool/luatools&type=date&theme=dark&legend=top-left&sealed_token=1SX6CDP2N0Emx5IbGfQmEz4TxM11iXtfLKL9K1utRzINJPEDv55f5XEYjliBUB1No6wbcWbMs-cSzO65OC7kAlMLAHJXjqmDoeRCM6hVtW9xd7fyg8cr2DG4gATwkgym1JvgPs4_PeGi6XMAm7_2CVXU9UxRLBW_GP4-Qmd3-AosSRCM1Nkm7dEr2_Ut" />
   <source media="(prefers-color-scheme: light)" srcset="https://api.star-history.com/chart?repos=madoiscool/luatools&type=date&legend=top-left&sealed_token=1SX6CDP2N0Emx5IbGfQmEz4TxM11iXtfLKL9K1utRzINJPEDv55f5XEYjliBUB1No6wbcWbMs-cSzO65OC7kAlMLAHJXjqmDoeRCM6hVtW9xd7fyg8cr2DG4gATwkgym1JvgPs4_PeGi6XMAm7_2CVXU9UxRLBW_GP4-Qmd3-AosSRCM1Nkm7dEr2_Ut" />
   <img alt="Star History Chart" src="https://api.star-history.com/chart?repos=madoiscool/luatools&type=date&legend=top-left&sealed_token=1SX6CDP2N0Emx5IbGfQmEz4TxM11iXtfLKL9K1utRzINJPEDv55f5XEYjliBUB1No6wbcWbMs-cSzO65OC7kAlMLAHJXjqmDoeRCM6hVtW9xd7fyg8cr2DG4gATwkgym1JvgPs4_PeGi6XMAm7_2CVXU9UxRLBW_GP4-Qmd3-AosSRCM1Nkm7dEr2_Ut" />
 </picture>
</a>

## Guest sessions

Choose **Continue as guest** on the welcome screen to use local features immediately, without
Discord or a network connection. This choice skips the welcome screen's optional installations.
Settings → Account lets you rename the local guest profile and link a Discord account later.
The profile and preferences are retained between launches. Protected downloads, subscription
checks and third-party API-key requirements continue to use the existing server authorization.

Account restoration reads the locally encrypted session without waiting for the network. Tokens
are refreshed only when a protected operation needs them. Temporary connection failures preserve
the saved account; revoked credentials require signing in again. Connection status distinguishes
an available network from a verified authentication response.

Local library names use the disk cache immediately while remote refresh runs in the background.
The desktop client uses WPF/MVVM on .NET 8, Supabase PKCE for Discord OAuth, and local JSON/DPAPI
storage; it has no Discord RPC or native Discord SDK dependency.

For guest downloads with your own Hubcap key, save it in Settings. Source checking then contacts
Hubcap directly without calling lua.tools. Hubcap's quota and key validation still apply.

For Walftech: search for a game or enter an AppID (short IDs such as `620` and SteamDB app links
are supported), then click **Get with FastLua** below the game card. An embedded WebView2 client
runs the official generator entirely in the background, without a visible internal or external tab/window.
Up to three game downloads run in parallel in separate InPrivate profiles, so one tab's cookies and
generator state cannot overwrite another game's session. Completed packages are installed in request
order; cancelling or failing one request releases its place. Waiting for installation does not occupy
a download slot. Provider WebViews resolve public HTTPS hosts through Cloudflare's `1.1.1.1` DoH
endpoint using an application-local tunnel. Website TLS validation remains enabled. This does not
change Windows DNS settings or enable WARP/VPN, and a failed DoH lookup reports a connection failure.
The native host windows start off-screen and are hidden before navigation, so WebView2 cannot leak a visible surface through WPF opacity. Normal HTTPS requests to explicitly listed advertising hosts may run inside this background session; unrelated popup destinations and external URI launches remain blocked. Progress remains
inside the app; there is no separate cancel button. Unavailable-game responses stop immediately with a clear message. Transfers show received/total bytes and time out after 30 seconds without new data. Progressing downloads can finish normally. Once the ZIP is captured, installation proceeds. If the site requires interactive verification or refuses the
request, the app reports it; it does not bypass the site's access checks.

Only ZIPs containing Lua files for the selected AppID are accepted. The existing installer places
Lua into Steam's `config/stplug-in` and manifests into `depotcache`. Replacements show the existing
diff confirmation inside the app. A ZIP is deleted only after successful installation; failed or
cancelled imports retain it in the app's temporary download folder. Manual file import remains
available. Discord sign-in, FastFetch, the original source-fetch action and the original Fixes page
remain available alongside Walftech.

The Steam plugin is named **BetterPlugin** in the app menu and plugin page. It adds **Add with BetterPlugin** on a game's store detail page, with Walftech
identified in its tooltip, alongside the original **Add via LuaTools** action, including games with an existing Lua file. The Walftech action uses the same native blue Steam style as Restart Steam and has no separate Steam-side cancel button. Status is kept in the button tooltip and screen-reader live region without adding a row below the button. Both source selection and
FastFetch remain in the original action. The Walftech action sends the selected AppID through the
existing local bridge and starts with the same Walftech/import flow as the desktop. The old LuaTools header
logo is hidden. No external tab is opened. An existing Lua replacement still requires confirmation
inside the app. A verified original frontend is bundled as a fallback for earlier Walftech-only caches.


BetterPlugin alone enables the fallback chain: **Walftech → OpenLua → Remlua → local package**.
An explicit missing-game response from Walftech starts the alternate sources. OpenLua uses its
official AppID deep link and normal UI; Remlua follows its normal short-link flow in hidden owned
WebViews. No visible browser tab or download dialog opens. Verification, quota and service checks
are preserved; a source that cannot complete without interaction stops and the next independent
source is tried. Cancelling an overwrite stops the whole chain. The desktop FastLua button retains
its single-provider behavior. In --offline mode a plugin request tries only the local source.

The local generator takes the AppID, reads Steam's local appinfo.vdf and config.vdf depot keys,
and creates the Lua automatically without requiring an existing Lua. It packages the game's
already cached real manifests with that Lua, or reuses existing Lua/Vault data when needed.
Steam metadata and keys stay local and are read only. Missing keys/manifests are reported;
AppIDs alone cannot reconstruct depot hashes, file lists or encryption keys. No Steam ownership
license is created. After a successful install, the normal LuaInstaller updates the app library,
recently added list and Vault. Failed generation never adds a phantom game.
**Add Locally** creates a real addappid() Lua entry even when no depot data is cached.
When complete local data exists it packages the real cached manifests instead. A bare entry does
not contain download keys, a manifest, or an account ownership license. Steam library visibility
requires an active compatible native Lua loader; the app does not claim live Steam verification.

Settings → Install behavior → Local add mode offers **OpenLuaPack** (default) and
**BetterSteamTools (GitHub)**. OpenLuaPack is the local Lua/package generator, not a separate native
Steam loader. BetterSteamTools mode uses the same compatible Lua format and requires that native
backend to be installed. Changing this preference never closes Steam or installs DLLs by itself.
The bundled v1.0.4 installation button uses the existing Steam-shutdown confirmation and restart flow.
Local add checks the native engine first. If missing, it opens that same confirmation and continues
the pending add only after successful installation. Declining setup writes no game files.
The native engine is the unmodified BetterSteamTools Release shared by both strategies; OpenLuaPack
is not presented as an independently implemented Steam client hook or universal license generator.
It works offline: the user's three DLLs were byte-matched against the official GitHub Release and
are embedded with pinned SHA256 checks. No .lib or .exp linker artifacts are shipped or installed.
Failed writes roll back previous payload files and do not select the new backend.

The unmodified third-party component is [BetterSteamTools v1.0.4](https://github.com/madoiscool/BetterSteamTools/tree/v1.0.4).
Its GPL-3.0 license and corresponding source archive are included in the embedded package, in
dist/BetterSteamTools-v1.0.4-*, and by Setup under ThirdParty/BetterSteamTools.
The existing Mode page still supports downloading updated builds through the original GitHub flow.

The portable build is `dist/BetterLuaTools.exe`. It bundles .NET and Microsoft's signed WebView2
bootstrapper. When Walftech first needs a missing runtime, the app installs it silently per user,
checks that WebView2 is available, and continues the same request. No companion installer file or
browser tab is required. This portable runtime installation needs internet; existing runtimes are
reused. Installation failure is reported without blocking local features. Cancelling a game request
stops that request while an already-started shared Microsoft installer may finish in the background.

For a complete installer, use **`dist/BetterLuaTools-Setup-x64.exe`**. It includes the app, .NET,
and the full offline WebView2 Runtime installer. That one Setup EXE can be moved or shared on its own;
neither the source project nor the `build`/`dist` folder is needed to install or run the app.
By default it installs into `%LocalAppData%\Programs\BetterLuaTools`, adds a Start menu shortcut,
automatically creates a desktop shortcut, and provides a Windows uninstaller and Start menu removal shortcut. The separate `dist/BetterLuaTools-Uninstall.exe` opens the registered official uninstaller from any location; it can also be found in the installed app folder. Setup works offline; Walftech generation/download needs internet.

Setup also updates an existing installation in place, preserving settings, saved sign-in/API keys,
guest profiles, LuaVault backups, browser cookies, caches and startup preferences. Existing Steam
integration selections are preserved, including Custom mode and a deliberately removed plugin.
Setup closes the running app before replacing its files and reports integration failures.

The in-app updater passes `/APPUPDATE=1`, which updates the application without replacing the selected
Steam engine or restarting Steam. A detached updater waits for the old process to exit, runs Setup,
then resumes the tray backend after success or failure. User data is preserved.

With BetterPlugin installed, the window's X button always hides the app to the tray, even when
Minimize to System Tray is off. The HTTP bridge, injector and downloads continue in the same background
process. Reopening BetterLuaTools restores that instance. To stop both explicitly, choose **Exit app
and BetterPlugin** from the tray menu. This is independent of the optional Windows sign-in preference.

For a local release build, run `scripts/Prepare-Release.ps1`, then `scripts/Build-Release.ps1`.
The GitHub release workflow builds and tests each new stable version before publishing its assets.

The Steam browser bridge automatically selects an available local port at launch using
`-cef-enable-debugging -devtools-port <port>`. The injector discovers the actual endpoint from the
selected Steam browser process and verifies listener ownership. It never uses port 8080 or probes
another application's CDP server. External/legacy Steam launches migrate automatically after CEF
startup, postponing the restart while a game is running; repeated startup failures are bounded.

## Requirements

- Windows 10/11
- [.NET 8 SDK](https://dotnet.microsoft.com/download/dotnet/8.0) (the released installer bundles a
  check for the .NET 8 **Desktop Runtime** and installs it if missing; [building from source](https://github.com/madoiscool/LuaTools/blob/main/CONTRIBUTING.md#building-from-source--developing) needs
  the full SDK

## Installation
You can find release builds on the [luatools website](https://lua.tools/app) or in the [releases](https://github.com/madoiscool/LuaTools/releases/latest) tab. 

## Credits / Adjacent software

- [Millennium](https://steambrew.app/): the Steam plugin framework whose injection API this app
  polyfills when Millennium isn't installed
- [Velopack](https://velopack.io/): installer and auto-update framework
- [DepotDownloaderMod](https://github.com/SteamAutoCracks/DepotDownloaderMod): downloads depot content
  from Steam's CDN, powering the Depots page's Download action. A fork of
  [DepotDownloader](https://github.com/SteamRE/DepotDownloader), fetched and run as a standalone tool
- [SteamAutoCrack](https://github.com/SteamAutoCracks/Steam-auto-crack): fetched and launched from the
  Downloads page
- [Steamless](https://github.com/atom0s/Steamless): removes SteamStub from game executables
- [CloudRedirect](https://github.com/Selectively11/CloudRedirect): Steam Cloud revival project, can be turned on via the mode page

## Licence

MIT. See [LICENSE](LICENSE).

<img width="100%" alt="928c14bad5bbc258894b050af1e17ba8" src="https://github.com/user-attachments/assets/90ed4a2b-6fec-4afa-a56d-4983ea190ddb" />

