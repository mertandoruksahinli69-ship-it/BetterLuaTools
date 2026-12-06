# BetterLuaTools 1.1.5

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
