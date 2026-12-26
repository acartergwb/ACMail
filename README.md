<img src="branding/acmail-512.png" alt="" width="128">

# ACMail

A fast Windows mail app for HCL Domino, written in C# / .NET 10. It talks to Domino
through the Domino REST API and updates itself from GitHub Releases.

It shows your inbox, sent mail, drafts, trash and folders, searches them, flags, moves and
deletes mail with undo, and writes and sends plain-text mail. It also shows your own calendar,
and makes, changes and deletes events that have no guests. The plan is in [docs/design.md](docs/design.md).

You need a Domino server with the REST API and its PIM module turned on. ACMail asks for
the server's address the first time it starts. No server is built in.

## Install

Download `ACMail-win-Setup.exe` from the
[latest release](https://github.com/acartergwb/ACMail/releases/latest) and run it once. After
that ACMail keeps itself up to date. The installer isn't signed, so Windows may warn the
first time: choose More info, then Run anyway.

## Build and test

Needs the .NET 10 SDK on Windows.

```sh
dotnet run --project tests/ACMail.Tests
dotnet publish src/ACMail.App -c Release -r win-x64 --self-contained -o publish
```
