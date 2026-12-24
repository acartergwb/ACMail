# ACMail

A fast Windows mail app for HCL Domino, written in C# / .NET 10. It talks to Domino
through the Domino REST API and updates itself from GitHub Releases.

Status: early. It signs in, shows your inbox, sent mail and folders, searches them, saves
attachments, flags, moves and deletes mail with undo, and writes and sends plain-text mail. There is no
installer yet.
The plan is in [docs/design.md](docs/design.md).

You need a Domino server with the REST API and its PIM module turned on. ACMail asks for
the server's address the first time it starts. No server is built in.

## Build and test

Needs the .NET 10 SDK on Windows.

```sh
dotnet run --project tests/ACMail.Tests
dotnet publish src/ACMail.App -c Release -r win-x64 --self-contained -o publish
```
