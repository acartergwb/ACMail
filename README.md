# ACMail

A fast Windows mail app for HCL Domino, written in C# / .NET 10. It talks to Domino
through the Domino REST API and updates itself from GitHub Releases.

Status: design. There is no app code yet. Start with [docs/design.md](docs/design.md).

You need a Domino server with the REST API and its PIM module turned on. ACMail asks for
the server's address the first time it starts. No server is built in.
