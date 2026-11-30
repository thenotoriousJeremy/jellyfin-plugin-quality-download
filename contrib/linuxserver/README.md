# linuxserver.io startup script

On the [linuxserver.io Jellyfin image](https://docs.linuxserver.io/images/docker-jellyfin), Jellyfin runs as a non-root user and can't write to its own web app folder, so the plugin can't add its ⋮ menu script and Downloads link by itself. This script does it as root each time the container starts.

1. Put `90-quality-download-web.sh` in a folder on the host, for example `./jellyfin-init/`, owned by root and executable:
   ```sh
   sudo chown root:root jellyfin-init/90-quality-download-web.sh
   sudo chmod 755 jellyfin-init/90-quality-download-web.sh
   ```
2. Mount the folder at `/custom-cont-init.d`:
   ```yaml
   volumes:
     - ./jellyfin-init:/custom-cont-init.d:ro
   ```
3. Recreate the container (`docker compose up -d jellyfin`).

It's safe to run on every start; it only adds what's missing.
