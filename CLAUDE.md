# Redlight repository rules

## Mac and Windows together

Redlight ships for macOS (`Sources/`, `Packages/RedlightCore`) and Windows 11 (`Windows/`). Every feature and every fix lands on both in the same change:

- A new feature, setting, command, app rule or Shortcuts/automation action gets its Windows counterpart (engine, CLI, tray panel or Settings, tests) alongside the Mac one.
- A bug fixed on one platform is checked on the other. Fix it there too, or say in the change why the other platform is not affected.
- Shared behaviour belongs in the Swift sources that both platforms compile (`Packages/RedlightCore`, and the Mac sources listed in `Windows/SwiftAutomation/policy-sources.json`) where it can.
- Update the Mac and Windows docs (`README.md`, `Windows/README.md`) and `CHANGELOG.md` together.
- Run the Mac tests (`swift test`) and the Windows validation workflow (`windows-validation.yml`) before merging.
