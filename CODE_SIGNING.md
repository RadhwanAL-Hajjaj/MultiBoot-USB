# Code signing policy

Free code signing for Windows releases is provided by [SignPath.io](https://about.signpath.io/), certificate by
[SignPath Foundation](https://signpath.org/). *(Pending approval — releases up to 1.0.0 are unsigned.)*

## What gets signed

Only binaries built from this repository's source by the project's GitHub Actions workflow:
`MultiBoot.exe`, `multiboot-cli.exe`, `mbmount.exe`, `mbmount32.exe` and the `MultiBoot-USB-Setup-*.exe` installer.
Third-party binaries shipped in `bootfiles/` (GRUB, wimboot) are not signed by this project.

## Team roles

| Role | Members |
|---|---|
| Committers and reviewers | [RadhwanAL-Hajjaj](https://github.com/RadhwanAL-Hajjaj) |
| Approvers (approve each signing request) | [RadhwanAL-Hajjaj](https://github.com/RadhwanAL-Hajjaj) |

All maintainers use multi-factor authentication on GitHub and SignPath. Every release is built on a GitHub-hosted
runner from a tagged commit; a signing request is approved manually by an approver before the signed files are published.

## Privacy

This program will not transfer any information to other networked systems unless specifically requested by the user
or the person installing or operating it. MultiBoot USB has no telemetry, update checks or accounts; it only reads the
ISO files you select and writes to the USB drive you select.
