# Deluge and Jackett setup

## Separate unfinished and finished downloads

1. In Deluge choose an unfinished directory and enable moving completed torrents to a separate folder. Check the Label plugin for overrides.
2. In Listenarr leave the Deluge **Download Path** blank to inherit those defaults. This field overrides the initial location for new transfers. Existing torrents retain their save paths.
3. Mount completed downloads in Listenarr. For example, if Deluge sees a shared directory at `/data/deluge/completed/` and Listenarr sees it at `/downloads/deluge/completed/`, add a remote path mapping for that pair. Keep the library separate.
4. Verify a test transfer by hash, check its final directory and play the imported book before enabling automatic removal. If Deluge lost a partial torrent, restore it at the existing location and force a recheck.

## Optional VPN routing

When Listenarr uses a Jackett feed, Jackett contacts the indexer. To test proxy routing, enable Privoxy in [binhex DelugeVPN](https://github.com/binhex/arch-delugevpn), restrict its port to trusted clients, and give Jackett the Docker host address and HTTP proxy port (normally 8118). Check the proxy exit IP and run a real search in addition to testing feed capabilities. Jackett can still make direct connections over its own network.

For full container routing, use one of the standalone Compose files below on the same Docker host as a running DelugeVPN container. Back up existing configuration and preserve your mounts, user IDs, environment and port mappings. Stop the previous instance before starting its replacement. Never share one writable configuration between running instances.

| Compose file | Service | Port to publish on DelugeVPN | Required host directory variables |
| --- | --- | --- | --- |
| docker-compose.jackett-vpn.yml | Jackett | 9117 | JACKETT_CONFIG |
| docker-compose.delugevpn.yml | Listenarr built from this checkout | 4545 | LISTENARR_CONFIG, LISTENARR_DOWNLOADS, LISTENARR_LIBRARY |

Set `DELUGEVPN_CONTAINER`, `PUID`, `PGID` and the corresponding absolute host paths in an environment file outside the build context. Adjust any custom mounts before startup. Publish the service port on DelugeVPN's LAN address and append it to `VPN_INPUT_PORTS`. Preserve existing firewall rules. Recreate dependent containers when replacing the VPN container.

```sh
docker compose --env-file /path/to/service.env -f docker-compose.jackett-vpn.yml config --quiet
docker compose --env-file /path/to/service.env -f docker-compose.jackett-vpn.yml up -d --build
```

Services sharing the VPN network can use loopback to reach one another. Remove the separate Jackett proxy setting when switching to shared networking. Verify LAN access, DNS, VPN exit IP and behavior during a controlled tunnel outage. To roll back, stop the replacement, restore the original port mappings and restart the previous service.
