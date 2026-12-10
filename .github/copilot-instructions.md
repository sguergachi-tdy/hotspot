# Hotspot repository rules

- Commit and push every Hotspot change straight to `main` on GitHub (`https://github.com/sguergachi-tdy/hotspot`). Do not open pull requests and do not leave work on feature, combined or local-only branches.
- Install Hotspot only from an installer made by `package.cmd -Version <x.y.z>` (or `package.ps1`). It refuses unless the checkout is clean and `HEAD` equals the freshly fetched GitHub `origin/main`. Never weaken, skip or work around that check, and never install from a feature branch, a combined branch, a `bin` build or a hand-run `vpk pack`.
- Before packaging, choose a version higher than the installed one (see `%LOCALAPPDATA%\Hotspot.Desktop\current\sq.version`) so the installer upgrades in place; History and captures stay in `%LOCALAPPDATA%\Hotspot`.
- After changing `package.ps1`, run `powershell -NoProfile -File tests\package-guard.ps1`.
- Follow `DESIGN.md` for all UI work. Hotspot has no tooltips.
