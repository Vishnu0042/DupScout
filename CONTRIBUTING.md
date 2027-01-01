# Contributing

DupScout is maintained by one person. Bug reports and ideas are welcome; responses may take a while.

**Licensing:** no licence has been chosen for the source code yet. Please open an issue before writing a pull request, so that the terms for your contribution can be agreed first.

## Reporting a bug
Use the bug report form. Say what you did, what you expected and what happened. Logs are in `%LOCALAPPDATA%\DupScout\logs` (installed) or `data\logs` (portable). **Remove personal file names and paths before attaching them.**

## Working on the code
* Build and test: `.\build.ps1`, or `dotnet test tests/DupScout.Tests`. See [docs/BUILD.md](docs/BUILD.md).
* The safety rules are enforced by tests and are not negotiable: scanning never writes to scanned files, nothing is deleted or overwritten, and only the model downloader uses the network.
* Tests must use their own temporary folders, never real user files.
* Keep changes small, and add a test that fails without them.
