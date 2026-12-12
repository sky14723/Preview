# Code signing policy

Free code signing provided by [SignPath.io](https://signpath.io), certificate by [SignPath Foundation](https://signpath.org).

## What is signed

Only files built from this repository by GitHub Actions ([.github/workflows/build.yml](.github/workflows/build.yml)) on GitHub-hosted runners:

- `Preview.exe` and `PreviewUpdater.exe` (x64 and ARM64)
- the installer `Preview-<version>-win-<arch>-setup.exe`

Third-party files shipped next to them (Windows App SDK, Win2D, PDFium, 7-Zip `7za.exe`) are included as published by their projects and are not signed by us. Their licenses are in [src/Preview/Licenses](src/Preview/Licenses).

Every signing request is approved by hand for a release. Nothing is signed from a local machine.

## Team roles

| Role | Members |
| --- | --- |
| Authors (committers) | [sky14723](https://github.com/sky14723) |
| Reviewers | [sky14723](https://github.com/sky14723) |
| Approvers (signing) | [sky14723](https://github.com/sky14723) |

Changes from people outside the team are reviewed before they are merged. All members use multi-factor authentication for GitHub and SignPath.

## Privacy policy

See [PRIVACY.md](PRIVACY.md). In short: Preview sends no data about you or your files anywhere. It only connects to the internet to check for and download updates (can be turned off), to download FFmpeg when you ask for it, and to send an error report when you press "오류 보고 보내기" after seeing exactly what will be sent.
