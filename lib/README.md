# Vendored libraries

`DecimalCorp.Licensing` is a copy from the VisionPilot repository (`E:\Projects\VisionPilot`, branch `modernisation`,
commit 7055568), the same copy ProductHub vendors. VisionPilot owns it and the formats in `DecimalCorp.Licensing/SPEC.md`
and `DecimalCorp.Licensing/UPDATES.md`. Do not change it here: change it in VisionPilot and copy it again, so Lookit,
the other products and ProductHub never disagree on the format.

Lookit uses it only for updates (`UpdateManager`, `HttpUpdateServer`, `UpdateText`, UPDATES.md). Lookit has no signed
licence: it sends its PC's request code with each check (`UpdateOptions.ForThisPc`), and ProductHub answers Lookit
without a licence (owner decision 2026-12-02).

`Directory.Build.props` gives the project the settings VisionPilot's own `Directory.Build.props` gives it there.
