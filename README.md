# ACMail

A fast Windows mail app for HCL Domino, written in C# / .NET 10. It talks to Domino
through the Domino REST API and updates itself from GitHub Releases.

Status: early. It signs in, copies the inbox into an encrypted local database, keeps it up
to date, and lets you read and search it as plain text. It cannot send or change mail yet.
The plan is in [docs/design.md](docs/design.md).

You need a Domino server with the REST API and its PIM module turned on. ACMail asks for
the server's address the first time it starts. No server is built in.

## Build and test

Needs the .NET 10 SDK on Windows.

```sh
dotnet run --project tests/ACMail.Tests
dotnet publish src/ACMail.App -c Release -r win-x64 --self-contained -o publish
```
