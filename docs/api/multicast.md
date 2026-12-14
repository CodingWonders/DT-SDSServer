# Multicast

`/api/multicast`: multicast transmissions (WDS "Multicast Transmissions"). Source: `src/Sds.Server/Controllers/ServerControllers.cs`, `src/Sds.Core/Multicast/MulticastService.cs`, `src/Sds.Core/Multicast/UdpMulticastSender.cs`, `src/Sds.Core/Multicast/MulticastProtocol.cs`.

SDS manages transmissions, their start criteria and the clients that joined them, and sends the image over UDP multicast once a transmission is active.

There is at most one transmission per image, as in WDS.

## Types and states

| Type | Starts |
|---|---|
| `AutoCast` | As soon as one client joins |
| `ScheduledCast` | When `startClientThreshold` clients are connected, or at `startTimeUtc` once at least one client is connected, whichever comes first. Or manually. |

| State | Meaning |
|---|---|
| `Waiting` | Created, start criteria not met yet |
| `Active` | Started |
| `Stopped` | Stopped by an administrator; clients can no longer join |

Start criteria of waiting transmissions are checked when a client joins and every 15 seconds. Active transmissions are resumed by the same check after a server restart, keeping their address, port and session id.

## How a transmission is sent

1. **Payload.** When a transmission becomes active, the image is exported (merged with `Res.RWM`) to a standalone WIM in `%ProgramData%\SDS\Staging\multicast\<imageId>\`, and its SHA-256 computed. The copy is reused until the image changes, and deleted with the transmission (or by the hourly cleanup once no transmission uses it). Until it is ready the transmission is `Active` with `session` null; a failure sets `lastError`, and `POST .../start` retries.
2. **Session.** The transmission takes the first free group address of the `multicastAddressStart`–`multicastAddressEnd` range and three ports from `multicastPortStart` (one per stream). The [transfer mode](../reference/enums.md#multicasttransfermode) gives the number of streams and `multicastMaxRateKbps` the rate of the fastest; each slower stream sends at a third of the previous one.
3. **Carousel.** Each stream sends every block of the WIM in order, then starts again, so clients that join late get the blocks they missed on the next pass. A stream only sends while a connected client that has not reached 100 % listens to it. Packets go out on every IPv4 interface that is up and supports multicast, with the `multicastTimeToLive` TTL.
4. **Repairs.** Clients ask for missing blocks with a NACK; those blocks are sent on the client's stream before the next carousel block.
5. **Supervision.** Every 2 seconds the server measures each client's throughput from its progress reports (over a 60 second window). A client receiving less than the next slower stream sends is moved there; on the slowest stream, a client below `multicastSlowClientThresholdKbps` is disconnected. Clients that stop reporting progress look slow, so report at least every 10 seconds.

No firewall rule is needed: multicast is outbound, and NACKs and progress go through the REST API. Routers must forward multicast (and `multicastTimeToLive` be raised) for clients on other subnets; switches with IGMP snooping deliver the traffic only to ports whose clients joined the group.

### Packet format

Every UDP datagram is one block: a 32 byte little endian header, then the data.

| Offset | Size | Field |
|---|---|---|
| 0 | 4 | Magic `SDSM` |
| 4 | 1 | Version, `1` |
| 5 | 1 | Type, `1` = data |
| 6 | 2 | Flags, `0` |
| 8 | 4 | Session id |
| 12 | 4 | Block index, from 0 |
| 16 | 4 | Total blocks |
| 20 | 2 | Data length of this packet |
| 22 | 2 | Reserved, `0` |
| 24 | 8 | File length |
| 32 | … | Data |

Block `i` holds the file bytes from `i * blockSize`. With the 1400 byte block size a packet is 1460 bytes on the wire, under the Ethernet MTU.

### Receiving a transmission

1. [Join](client.md#post-apiclientmulticastimageidjoin) the image's transmission and find your `clientId` by MAC address.
2. [Poll the transmission](client.md#get-apiclientmulticastid) every few seconds until `session` is set (the first start exports the image, which can take minutes).
3. Bind a UDP socket to the `port` of your stream (stream 0 first), join the group `address` on the interface facing the server, and preallocate a file of `fileLength` bytes.
4. Write each packet whose session id matches at `blockIndex * blockSize`, and track the blocks received.
5. [Report progress](client.md#post-apiclientmulticastidclientsclientid) (percent of blocks received) at least every 10 seconds. When the response's `stream` changes, switch to that stream's port. A `409` means you were disconnected: fall back to the share if `fallbackToUnicast` is true.
6. Once a whole pass has gone by (`totalBlocks` packets since you joined), [NACK](client.md#post-apiclientmulticastidclientsclientidnack) the blocks still missing, in runs, and repeat until none are.
7. Check the file's SHA-256 against `sha256`, report `percent=100&leave=true`, and apply the WIM (index 1).

## GET /api/multicast

Lists transmissions by name. **Reader**. Response `200`: array of [MulticastDto](../reference/models.md#multicastdto).

## GET /api/multicast/{id}

Returns one transmission with its clients. **Reader**. Response `200`: [MulticastDto](../reference/models.md#multicastdto). `404`.

## POST /api/multicast

Creates a transmission. **Admin**.

Request body: [MulticastRequest](../reference/models.md#multicastrequest)

```json
{ "name": "Win11 Lab", "installImageId": 12, "type": "ScheduledCast", "startClientThreshold": 10, "startTimeUtc": "2026-11-26T07:00:00Z" }
```

`startClientThreshold` and `startTimeUtc` are ignored for `AutoCast`.

Response `201` with `Location` and the [MulticastDto](../reference/models.md#multicastdto).

Errors: `400` when `name` is empty, a `ScheduledCast` has neither threshold nor start time, the threshold is below 1, or the image does not exist. `409` when the name is taken or the image already has a transmission.

## POST /api/multicast/{id}/start

Starts a transmission now, whatever its criteria. On an active transmission with a `lastError`, clears it and tries again. **Admin**. No body. Response `200`: [MulticastDto](../reference/models.md#multicastdto).

## POST /api/multicast/{id}/stop

Stops sending, releases the session's address and disconnects the clients. **Admin**. No body. Response `200`: [MulticastDto](../reference/models.md#multicastdto).

## DELETE /api/multicast/{id}

Deletes a transmission (stopping it first if active) and its cached payload. **Admin**. Response `204`. `404`.

## DELETE /api/multicast/{id}/clients/{clientId}

Disconnects one client (sets its `leftUtc` and `disconnectReason`); its next progress report gets `409`. **Admin**. Response `204`. `404`.

## Client side

Clients join with [`POST /api/client/multicast/{imageId}/join`](client.md#post-apiclientmulticastimageidjoin), wait for the session with [`GET /api/client/multicast/{id}`](client.md#get-apiclientmulticastid), report progress with [`POST /api/client/multicast/{id}/clients/{clientId}`](client.md#post-apiclientmulticastidclientsclientid) and ask for missed blocks with [`POST .../nack`](client.md#post-apiclientmulticastidclientsclientidnack). See [Receiving a transmission](#receiving-a-transmission).
