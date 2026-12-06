# BetterLuaTools 1.1.5 verification

Target: Windows x64, .NET 8 WPF. Own update repository: mertandoruksahinli69-ship-it/BetterLuaTools.

- Local 1.1.4 Release suite: 533 passed, 0 failed, 0 skipped (51 seconds). The same suite runs again for each release in CI.
- Localization structure: 29 language files, 637 keys, valid XML and matching placeholders. New update labels are Turkish/English; other locales use English for these new labels.
- Update regressions cover numeric stable-version ordering, downgrade/prerelease/draft rejection, wrong repository/URL/digest rejection, verified staging and tampered payload cleanup.
- Lifecycle regressions cover installed plugin + close-to-tray disabled, explicit full exit, and silent protocol installs retaining the backend.
- GitHub application-only installation uses /APPUPDATE=1 to preserve integrations and user data. Upstream /check-updates still returns disabled without contacting upstream feeds.
- Two-version installer fixture passed; seven profile/session sentinels were preserved. The real detached updater was also exercised against a small isolated application/installer fixture: it waited for the old process, replaced the executable, preserved the saved profile and resumed the new backend with --minimized --tray-locked.
- CI runs the release suite and profile-preserving installer upgrade fixture before publishing a draft release and then promoting it to stable. Its TRX result is saved as a workflow artifact.

Build/input preparation verifies pinned Inno Setup and extraction-tool hashes and Microsoft's WebView2 installer signature. Third-party source and licence bundles accompany the distribution.

The 1.1.5 packaging correction uses Microsoft's standalone x64 runtime link and rejects runtime files smaller than 50 MiB in both preparation and compilation. This prevents the online bootstrapper from being mistaken for the offline runtime.

Application builds do not carry a publisher Authenticode signature. Hash verification is separate from code signing. A clean Windows VM installation and live download of a future version are not claimed by this report.
