# BetterLuaTools 1.1.7 verification

Target: Windows x64, .NET 8 WPF. Own update repository: mertandoruksahinli69-ship-it/BetterLuaTools.

- Local 1.1.7 Release suite: 560 passed, 0 failed, 0 skipped. The same suite runs again for each release in CI.
- Localization structure: 29 language files, 655 keys, valid XML and matching placeholders. New update labels are Turkish/English; other locales use English for these new labels.
- Live 1.1.7 test: Super Auto Pets (AppID 1714040) had no local Lua or Steam library overview before the request. The AppID was sent through the real provider flow; a fresh 124,024-byte package was rebuilt, archived as OpenLuaPack and installed. All three installed binary manifests matched the downloaded package byte-for-byte. Steam then exposed the app as owned/visible. Both BetterPlugin and OpenLuaPack actions were present and visible on its real Steam store page. No Steam restart was needed.
- OpenLuaPack regressions cover empty-cache installation, live-only source selection, incomplete/mismatched package rejection, nested manifest ZIP handling, provider refusal/cancellation and retaining OpenLuaPack mode on retry. Hidden WebView2 clients exercise the real download, rebuild and import path in parallel.
- Download recovery regressions cover retained packages, cancellation and import failure, restart recovery, tamper rejection, no-network reinstallation and cancellation-before-retry. The hidden WebView2 integration test verifies that a real browser download is archived before its staging file is removed.
- Update regressions cover numeric stable-version ordering, downgrade/prerelease/draft rejection, wrong repository/URL/digest rejection, verified staging and tampered payload cleanup.
- Lifecycle regressions cover installed plugin + close-to-tray disabled, explicit full exit, and silent protocol installs retaining the backend.
- GitHub application-only installation uses /APPUPDATE=1 to preserve integrations and user data. Upstream /check-updates still returns disabled without contacting upstream feeds.
- Two-version installer fixture passed; seven profile/session sentinels were preserved. The real detached updater was also exercised against a small isolated application/installer fixture: it waited for the old process, replaced the executable, preserved the saved profile and resumed the new backend with --minimized --tray-locked.
- CI runs the release suite and profile-preserving installer upgrade fixture before publishing a draft release and then promoting it to stable. Its TRX result is saved as a workflow artifact.

Build/input preparation verifies pinned Inno Setup and extraction-tool hashes and Microsoft's WebView2 installer signature. Third-party source and licence bundles accompany the distribution.

The 1.1.5 packaging correction uses Microsoft's standalone x64 runtime link and rejects runtime files smaller than 50 MiB in both preparation and compilation. This prevents the online bootstrapper from being mistaken for the offline runtime.

Application builds do not carry a publisher Authenticode signature. Hash verification is separate from code signing. A clean Windows VM installation and live download of a future version are not claimed by this report.
