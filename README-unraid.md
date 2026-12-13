# Flappy With Your Friends — unRAID deployment

One Docker container serves everything: the web client (static files) and the
WebSocket lobby server on a single port (default **8080**, override with `PORT`).
TLS is terminated by your reverse proxy; the browser talks `wss://` to the same
host and path.

## 1. Build the image

On the unRAID box (or anywhere with docker), from the `flappy-exe` folder:

```
docker build -t flappy:latest .
```

## 2. Configure PostgreSQL and run Flappy

Use a dedicated PostgreSQL 18 database and set `FLAPPY_POSTGRES`. The game applies pending schema migrations before listening on port 8080. If the runtime login has restricted permissions, have the deployment job run the image with `--migrate` using the migration login and grant access to any new tables before starting the game. The [database runbook](docs/database.md) covers Genesis adoption, runtime grants, legacy imports, readiness, and rollback.

### Upgrade to 2.2.7

The release image is `ghcr.io/matthewaasi/flappy-with-your-friends:2.2.7`. Back up the database and follow the [upgrade procedure](docs/database.md#deploy-an-image). The `20261213014032_GameReplays` migration adds the replay tables. For a restricted runtime login, follow the [replay grants](docs/database.md#admin-replays) before starting the container.

To look up recordings by guest IP, set **Replay IP key** in the Unraid template before admitting players. Use a persistent base64 secret of at least 32 random bytes, such as one generated with `openssl rand -base64 32`. If using a reverse proxy, set **Replay trusted proxies** to the immediate proxies' IP addresses as seen by the container. Verify the deployment by playing a guest run and finding it under **Admin → Replays** using its IP address.

## 3. Reverse proxy for your domain

**Caddy** (simplest — automatic HTTPS):

```
game.example.com {
    reverse_proxy 127.0.0.1:8080
}
```

**nginx**:

```
server {
    listen 443 ssl;
    server_name game.example.com;
    # ssl_certificate ...;  (your cert of choice)

    location / {
        proxy_pass http://127.0.0.1:8080;
        proxy_http_version 1.1;
        proxy_set_header Upgrade $http_upgrade;      # WebSocket upgrade
        proxy_set_header Connection "upgrade";
        proxy_set_header Host $host;
        proxy_set_header X-Forwarded-For $remote_addr;
        proxy_read_timeout 3600s;                    # keep long-lived WS alive
    }
}
```

**SWAG / reverse proxy apps**: same idea — forward the domain to the container
with WebSocket upgrade support enabled (most templates have a "Websockets"
toggle) and a long read timeout.

The client picks `wss://` automatically when the page is served over HTTPS,
so no configuration is needed in the game itself.

## 4. Notes

- The music (`wwwroot/audio/*.wav`) is the shipped "Wing It!" arcade
  soundtrack: title / lobby / dead cues plus the adaptive `Phase_N` gameplay
  score. It ships inside the image; the server scans the folder at startup and
  serves the phase list at `/api/music`, so dropping in more `Phase_N_Entry` /
  `Phase_N_Loop` pairs needs no code change. The flap quack is still rendered
  by the C# synth at build time (`--render-assets`).
- Multiplayer is a single shared lobby: everyone who opens the page plays
  together, readying up between synchronized rounds.
