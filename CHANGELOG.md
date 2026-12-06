# BetterLuaTools 1.1.7

- Adds **Download with OpenLuaPack** next to the BetterPlugin action in Steam.
- OpenLuaPack now sends the selected AppID through the live Walftech/OpenLua/Remlua provider flow. It never reads local Lua variants, appinfo/config files or cached manifests to create the package, and never falls back to an empty AppID registration.
- Rebuilds packages from newly downloaded data only after validating the selected AppID, depot keys, binary manifest identities and version pins. Incomplete packages are rejected; provider verification/authorization failures stop the chain.
- Desktop OpenLuaPack mode uses the same live flow. Downloads remain cancelable, ordered at installation and retryable in Settings.

## BetterLuaTools 1.1.6

- Settings now lists downloaded game packages and active/failed provider requests with **Retry download** and cancel actions.
- Retrying an active download cancels it and waits for its browser/importer to stop before starting another request for that game.
- Validated FastLua/BetterPlugin packages survive successful, failed or interrupted imports and app updates. **Install saved package** reuses the file without a new network request and keeps installs in request order.
- Settings can recover valid completed packages from the app’s old temporary download folder; incomplete packages stay untouched.
- Updates retain sign-in sessions, settings and API keys. The detached-updater fixture additionally checks encrypted-session and settings backup bytes.

## BetterLuaTools 1.1.5

- Corrects the release build's WebView2 download to the full offline x64 runtime. Compiler/build preparation rejects a small online bootstrapper even if it has a valid Microsoft signature.
- Retains the GitHub update channel and persistent plugin backend introduced in 1.1.4.

## BetterLuaTools 1.1.4

- Application updates now use this project's own stable GitHub Releases channel.
- Settings shows update status and offers an explicit install/restart action. Startup and six-hour checks do not install silently.
- Installer downloads require the SHA-256 digest and exact size published by GitHub. Foreign, draft and prerelease assets are rejected.
- App updates preserve settings, sign-in, API keys, Lua files, manifests and the selected Steam engine. Steam is not restarted by an app-only update.
- Closing the window keeps BetterPlugin's bridge, downloads and injector running when the plugin is installed. Use the tray's explicit **Exit app and BetterPlugin** action to stop both.
- The upstream LuaTools application/plugin updater remains disabled.

The Windows app is distributed without a publisher signing certificate. Release asset hashes are available in SHA256SUMS.txt.
