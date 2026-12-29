# Server

`/api/server`: server information, run time policy, reconciliation, the server wide client unattend and migration from WDS. Source: `src/Sds.Server/Controllers/ServerControllers.cs` and `WdsController.cs`.

## GET /api/server

Server status and statistics. **Reader**.

Response `200`:

| Field | Type | Description |
|---|---|---|
| `server` | string | Host name used in UNC paths (`PublicServerName`, or the machine DNS name) |
| `version` | string | Server assembly version |
| `root` | string | `<Volume>\SDSREMINST` |
| `shares.images` | string | UNC path of the `images` share |
| `shares.drivers` | string | UNC path of the `drivers` share |
| `folders.pxeCore` | string | Local path of `PXECORE` |
| `folders.images` | string | Local path of `IMAGES` |
| `folders.drivers` | string | Local path of `DRIVERS` |
| `dataDirectory` | string | Database, logs and staging folder (default `%ProgramData%\SDS`) |
| `activeDirectory` | bool | True when Active Directory integration is enabled |
| `counts.imageGroups` | int | |
| `counts.images` | int | |
| `counts.driverPackages` | int | |
| `counts.driverGroups` | int | |
| `counts.computers` | int | |
| `counts.pendingDevices` | int | Records with status `Pending` only |
| `counts.multicastTransmissions` | int | |

See [Getting started](../getting-started.md#first-request) for an example.

## GET /api/server/settings

Returns the run time policy. **Reader**.

Response `200`: [ServerSettings](../reference/server-settings.md).

## GET /api/changes

Waits until data changes, so that a management client can keep its lists up to date without polling. **Reader**. Source: `src/Sds.Server/Controllers/ChangesController.cs`.

| Query | Default | Notes |
|---|---|---|
| `since` | none | `token` of the previous answer. Without one, or with one from before a restart of the server, the answer comes at once with `all` set |
| `wait` | 20 | Longest wait in seconds, 0 to 60 |

Response `200`: `{ "token": "4f0c2a9be1d7-42", "all": false, "changed": ["images", "imageGroups"] }`. `changed` is empty when the wait ended without a change. Changes made between two requests are not lost: they are in the next answer.

| Topic | Read again |
|---|---|
| `imageGroups`, `images` | Image groups, images |
| `drivers`, `driverGroups` | Driver packages, driver groups |
| `computers`, `pendingDevices` | Known computers, pending devices |
| `multicast` | Transmissions and their clients |
| `jobs` | Jobs. A running job changes about once a second |
| `clientLogs` | Client logs |
| `settings` | Server settings, server wide client unattend files |

`503` means that the server is stopping.

## GET /api/web-console

Whether the Web Console is turned on (`webConsoleEnabled` in the [server settings](../reference/server-settings.md)). **Anonymous**: the console host asks it without credentials. Source: `src/Sds.Server/Controllers/WebConsoleController.cs`.

Response `200`: `{ "enabled": true }`.

## PUT /api/server/settings

Replaces the run time policy. **Admin**. Send the whole object: missing fields take their default value.

Request body: [ServerSettings](../reference/server-settings.md). Response `200`: the saved settings.

Errors `400`:

- `pendingPollIntervalSeconds` not between 1 and 3600
- `pendingMaxRetries` less than 1
- invalid multicast port or address range
- `accountLocation` is `Specific` without `organizationalUnit`
- `namingPolicy` cannot be parsed (see [Naming policy](../reference/naming-policy.md))

```powershell
$s = Invoke-RestMethod "$api/server/settings" -UseDefaultCredentials
$s.responsePolicy = 'All'
Invoke-RestMethod "$api/server/settings" -Method Put -UseDefaultCredentials `
  -ContentType 'application/json' -Body ($s | ConvertTo-Json)
```

## POST /api/server/reconcile

Brings the database and the share back in line, for example after files were copied in or removed by hand, or after restoring a database backup. **Admin**. Runs synchronously (no job). The same pass runs at every server start.

It:

- adds image groups and metadata WIMs found in `IMAGES` but missing from the database,
- recreates the folder of groups that exist in the database but not on disk,
- marks images whose files are missing as `Missing`, and missing images that are back as `Ready`,
- registers driver folders found in `DRIVERS`, and reports packages whose folder is gone.

Response `200`: [ReconcileReport](../reference/models.md#reconcilereport).

```json
{
  "groupsImported": [],
  "groupsRecreated": [],
  "imagesImported": ["Windows 11\\install-(2).wim"],
  "imagesMissing": [],
  "imagesRestored": [],
  "driversImported": [],
  "driversMissing": [],
  "driverFoldersIgnored": [],
  "errors": []
}
```

## GET /api/server/client-unattend/{architecture}

Returns the server wide WDS client unattend for an architecture. **Reader**.

| Parameter | In | Description |
|---|---|---|
| `architecture` | path | `x86`, `amd64`, `arm64`... (aliases accepted, see [Conventions](../conventions.md#identifiers)) |

Response `200` `application/xml`: the XML. `404` (no body) when none is set.

This is the client unattend given to clients that have no device specific one.

## PUT /api/server/client-unattend/{architecture}

Sets the server wide client unattend. **Admin**.

- Content type: `application/xml`, `text/xml` or `text/plain`.
- Body: the raw XML (not JSON).
- Response `204`. `400` when the XML is not well formed or the architecture is unknown.

```powershell
Invoke-RestMethod "$api/server/client-unattend/amd64" -Method Put -UseDefaultCredentials `
  -ContentType 'application/xml' -InFile .\WDSClientUnattend.xml
```

## DELETE /api/server/client-unattend/{architecture}

Removes the server wide client unattend of an architecture. **Admin**. Response `204`, also when none was set.

## GET /api/server/wds

Whether the SDS server machine is also a WDS server. **Reader**.

Response `200`: `{ "installed": true, "running": true }`. A migration needs `running`.

## GET /api/server/wds/inventory

Everything the migration from WDS can carry over: server settings, client unattend files, image groups with their images, filters and permissions, boot images, driver groups and packages, prestaged devices and multicast transmissions. **Admin**, because unattend files may hold passwords. WDS is only read. This can take a minute.

Response `200`: `WdsInventory` (see `src/Sds.Core/Wds/WdsModels.cs`). What could not be read is listed in `warnings`. `409` when WDS is not running or not configured.

Driver packages carry `infPath`, a path on the server: pass it as `sourcePath` to [POST /api/drivers/import](drivers.md).

## POST /api/server/wds/image-groups/{name}/copy

Copies a WDS image group to `IMAGES` and registers its images. **Admin**. Response `202` with a [job](uploads-and-jobs.md) of type `CopyWdsImageGroup`; its result is `{ group, images, bytes, warnings }`. A failed copy is removed.

```json
{ "images": ["install.wim"] }
```

`images` lists the metadata WIM files to copy. `Res.RWM` is copied whole; [compact](image-groups.md) the group afterwards when images were left out. `404` when WDS has no such group, `409` when SDS already has one or WDS is not running.

## POST /api/server/wds/boot-image

Makes a WDS boot image the boot image SharpPXE serves (`winpe\boot.wim`). The previous one is kept as `boot.wim.bak`. **Admin**. Response `202` with a job of type `CopyWdsBootImage`.

```json
{ "architecture": "x64", "fileName": "boot.wim" }
```

## POST /api/server/wds/stop

Stops the WDS service, sets it to Disabled, and restarts SharpPXE when it runs as a service so it can use the PXE ports. WDS data is left in place. **Admin**.

Response `200`: `{ "pxeServerRestarted": true }`, with `warning` when SharpPXE could not be restarted.
