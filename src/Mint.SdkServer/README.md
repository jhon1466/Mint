# Mint.SdkServer

Local HTTP host for Mint's generated server list and game resources. The launcher request `GET /clientRes/OB-NTE-ServerList/serverlist_hhOS.json` and legacy `/serverlister/{profile}` route serialize a district from `ServerLists:{profile}` configuration. No capture or saved response is read. `appsettings.json` includes `pro` and `test` examples with district identity, endpoint, localized messages, and protocol fields. The JSON field names/types follow the observed schema; values are Mint-owned configuration. `LastUpdated` is generated at request time.

`/gameResource/{path}` serves files under `ResourcesRoot` with traversal protection. The official HTTPS SDK login remains untouched; this service does not implement account login. HTTP was verified locally, but the game client's acceptance of the generated server list has not been re-tested after this change.

Run on loopback:

```powershell
$env:ASPNETCORE_URLS = 'http://127.0.0.1:18080'
dotnet run --no-launch-profile --project src/Mint.SdkServer --configuration Release
```

Override district settings with standard ASP.NET Core configuration, for example:

```powershell
$env:ServerLists__pro__SessionName = 'Mint QA'
$env:ServerLists__pro__Port = '30031'
```
