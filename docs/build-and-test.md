# Build & test

```powershell
dotnet build dotnet-efcore-mcp.slnx
dotnet test dotnet-efcore-mcp.slnx
```

(Note: the solution file is `dotnet-efcore-mcp.slnx`, the newer XML-based solution
format — not a classic `.sln`. `dotnet build`/`dotnet test` from the repo root also
auto-discover it without naming it explicitly.)

The EF Core 11 build uses the same sources with `-p:EfCoreMajor=11` and the .NET 11 SDK; run it from
`eng/sdk11`, because the root `global.json` pins SDK 10:

```powershell
cd eng/sdk11
dotnet build ../../dotnet-efcore-mcp.slnx -p:EfCoreMajor=11
../../.a/ef11/bin/DotnetEfCoreMcp.Server.Tests/debug/DotnetEfCoreMcp.Server.Tests.exe
```
