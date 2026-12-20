# Dockhand MCP server

`DockhandCLI.Mcp` is an [MCP](https://modelcontextprotocol.io) server that lets AI apps such as Claude, ChatGPT, Grok,
Cursor and Claude Code manage Docker through Dockhand. It runs as a container next to Dockhand. Each person connects
with their own Dockhand account, and the app acts with exactly that account's access.

It uses the same Dockhand API client as the `dockhand` CLI, so container, stack and update handling behave the same.

## How sign-in works

The server is an OAuth 2.1 authorization server and an MCP resource server in one, following the MCP authorization
spec. AI apps discover it from the connector URL alone.

1. The user adds `https://<your-mcp-host>/mcp` as a custom connector. The app finds the sign-in endpoints through
   `/.well-known/oauth-protected-resource/mcp` and `/.well-known/oauth-authorization-server`.
2. The app opens `/connect/authorize` in a browser. The page shows which app is asking, where it will send the user
   back, and which Dockhand it is for.
3. The user signs in with one of two methods:
   - **Dockhand username and password**, plus the MFA code if the account has one. The server signs in to Dockhand
     once, creates a Dockhand API token named `MCP: <app> (<date>)` that expires after `Dockhand:TokenLifetimeDays`
     (90 by default), and signs out again. It never stores the password.
   - **A Dockhand API token** the user pastes, for accounts that use single sign-on or a passkey. The token remains
     theirs to manage: deleting it in Dockhand ends the connection.
4. The app gets an OAuth access token (30 minutes) and a refresh token (30 days, rotated on use) for this server.
   It never sees the Dockhand token.

Every connection has its own Dockhand token. The server stores it encrypted with ASP.NET Core Data Protection and
sends it as `Authorization: Bearer dh_…` on each Dockhand call the app's tools make.

### When a connection ends

- The user disconnects the app, or the app stops refreshing for 30 days: hourly housekeeping notices the refresh
  token has gone and ends the connection.
- The Dockhand token expires, or Dockhand rejects it (for example, it was deleted in Dockhand): the connection ends
  at the first rejected call, and the app is told to reconnect.
- A sign-in that never reaches the app is dropped after an hour.

Dockhand lets only a signed-in session delete API tokens, never a token itself. The tokens of ended password
connections are therefore deleted the next time that user signs in with their password through this server. They
also expire on their own after `TokenLifetimeDays`. Dockhand allows at most 25 tokens per user; if a user hits the
limit, they can delete old `MCP: …` tokens in Dockhand under their profile.

### Protecting Dockhand's sign-in lockout

Dockhand locks an IP address out for 5 minutes after 10 failed Bearer attempts. Every request from this server comes
from one IP, so a few bad tokens could lock everyone out. To prevent that:

- password and token sign-ins are limited per user IP: `SignIn:AttemptsPerIpPer10Minutes`, 10 by default;
- pasted tokens are checked for the `dh_` format before they are sent, and after `SignIn:TokenFailuresPer5Minutes`
  (5 by default) rejected tokens, token sign-in pauses for everyone;
- a connection whose token Dockhand rejects is ended at once instead of being retried.

If Dockhand's authentication is turned off, the server refuses sign-ins and tool calls: without authentication,
Dockhand can't say whose access a call should have.

## Tools

| Tool | What it does | Annotations |
|---|---|---|
| `whoami` | The Dockhand server, the signed-in user, the connection's token and expiry | read-only |
| `list_environments` | Docker environments the user can access | read-only |
| `list_containers` | Containers on one environment, or a search across all of them | read-only |
| `inspect_container` | Docker's inspect data for one container | read-only |
| `get_container_logs` | Last 1–5000 lines, optionally within a since/until window; capped at 100,000 characters | read-only |
| `container_action` | start, stop, restart, pause or unpause | destructive |
| `check_updates` | Which containers have newer images: Dockhand's last check, or `fresh=true` to check the registries now (reports progress) | read-only |
| `update_container` | Pulls and recreates one container with the latest image for its tag | destructive |
| `list_stacks` | Compose stacks and their containers | read-only |
| `get_stack_compose` | A stack's compose file | read-only |
| `stack_action` | start, stop, restart, deploy (with pull, build, force-recreate) or down (optionally removing volumes); reports progress | destructive |
| `list_images` | Images on one environment | read-only |
| `get_system_info` | Dockhand's version, or an environment's Docker host details | read-only |

Environments are named by name or id. If one is not given, the server uses `Dockhand:DefaultEnvironment`, or the only
environment if there is just one. Otherwise the agent is asked to choose. Containers are named by name, full id, or
an id prefix of at least 12 characters.

Destructive tools are annotated as such, so apps ask the user before calling them, and the server's instructions
tell the agent to confirm first.

## Deploying

The deployment files sit at the repository root, as in Belugga.Wiki:

| File | Purpose |
|---|---|
| `push-image.ps1` | Builds `src/DockhandCLI.Mcp/Dockerfile` and pushes `dockerregistry.beluggaservices.com/dockhand-mcp`, tagged with the commit and `latest` |
| `docker-compose.yml` | The stack. It lists every setting under its .NET key name (`Dockhand__BaseUrl`), each read from the variable of the same name |
| `.env.example` | Every variable, with a description. Copy it to `.env`, which git ignores |
| `new-oauth-certificates.ps1` | Creates the OAuth signing and encryption certificates and writes them into `.env` |

```powershell
.\push-image.ps1
```

### First deployment

1. Create the OAuth signing and encryption certificates:

   ```powershell
   .\new-oauth-certificates.ps1
   ```

   This creates `.env` from `.env.example` if it doesn't exist yet. It then sets the four
   `OAuth__Credentials__Signing__*` / `OAuth__Credentials__Encryption__*` lines and loads both certificates back to
   check them. Keep a copy of `.env` in the password manager. Replacing the certificates later makes every
   connected app sign in again, so the script refuses to replace them without `-Force`.
2. In `.env`, set `App__PublicBaseUrl` (the public https origin) and `Dockhand__BaseUrl` (Dockhand's URL as the
   container can reach it). Change any other value you need; `.env.example` describes each one.
3. Create a Dockhand stack from `docker-compose.yml`, and enter the values from `.env` as the stack's environment
   variables. Or run `docker compose up -d` next to the `.env` file.
4. Point the reverse proxy (TLS) for `App__PublicBaseUrl` at `APP_PORT` (8080 by default). The container honours
   `X-Forwarded-Proto` and `X-Forwarded-For` from any proxy, so publish the port only to the proxy.
5. Add `<App__PublicBaseUrl>/mcp` as a custom connector in the AI app.

The `dockhand-mcp-data` volume holds the SQLite database and the Data Protection key ring. If you lose it, every
connection has to sign in again. Its Dockhand tokens are then orphaned until they expire, or until each user's next
password sign-in deletes them.

The key ring is stored unencrypted on that volume unless you set `DataProtection__Certificate__Base64` and
`DataProtection__Certificate__Password`. Anyone who can read the volume could decrypt the stored Dockhand tokens, so
keep it on the Docker host only.

### Health

- `/alive`: the process is up. The image's `HEALTHCHECK` uses it.
- `/health`: Dockhand answers and the database opens. Use it for monitoring, not for restarts.

## Configuration

All settings can be set with environment variables (`Section__Key`) or in `appsettings.json`.

| Setting | Default | Meaning |
|---|---|---|
| `App:PublicBaseUrl` | (required) | Public https origin; the OAuth issuer and the MCP resource derive from it |
| `Dockhand:BaseUrl` | (required) | The Dockhand server |
| `Dockhand:DisplayName` | host name | Name shown on the sign-in page and in `whoami` |
| `Dockhand:TokenLifetimeDays` | 90 | Expiry of tokens created for password sign-ins; 0 means they never expire |
| `Dockhand:RequestTimeoutSeconds` | 100 | Timeout for each Dockhand request |
| `Dockhand:DefaultEnvironment` | none | Environment id that tools use when none is given |
| `SignIn:AttemptsPerIpPer10Minutes` | 10 | Sign-in attempts per user IP |
| `SignIn:TokenFailuresPer5Minutes` | 5 | Rejected pasted tokens before token sign-in pauses |
| `SignIn:AllowTokenSignIn` | true | Offer the "Use a Dockhand API token" option |
| `Mcp:AllowedOrigins` | none | Browser origins allowed to call `/mcp`; requests without an Origin header (all native apps) are allowed |
| `Mcp:RateLimitPerMinute` | 120 | Requests to `/mcp` per connection per minute |
| `Mcp:MaxRequestBodyBytes` | 1 MiB | Largest request to `/mcp` |
| `OAuth:Credentials:Mode` | Development | `Certificate` in production; `Development` and `Ephemeral` are accepted only in Development |
| `OAuth:Cimd:Enabled` | true | Register apps from their client metadata documents (Claude, ChatGPT, Grok, Cursor) |
| `ConnectionStrings:Database` | `/data/db/dockhand-mcp.db` in the image | SQLite database |
| `DataProtection:KeyRingPath` | `/data/dataprotection-keys` in the image | Key ring directory |

## Running locally

```powershell
dotnet user-secrets set "Dockhand:BaseUrl" "https://your-dockhand" --project src/DockhandCLI.Mcp
```

```powershell
dotnet run --project src/DockhandCLI.Mcp
```

The server listens on `http://localhost:5280` with development OAuth certificates. To try it from Claude Code:

```powershell
claude mcp add --transport http dockhand http://localhost:5280/mcp
```

## Tests

`tests/DockhandCLI.Mcp.Tests` runs the whole server in memory against a fake Dockhand. It covers:

- the sign-in flows: password, MFA, pasted token, deny, wrong password, antiforgery, auth disabled;
- refresh and revocation;
- MCP tool calls over Streamable HTTP;
- ending a connection when Dockhand rejects its token;
- housekeeping.
