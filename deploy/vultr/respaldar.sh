#!/bin/bash
# Respaldo diario de la base. Conserva los últimos 14.
set -euo pipefail
. "$(dirname "$(readlink -f "$0")")/comun.sh"
umask 077; mkdir -p respaldos
archivo="respaldos/diario-$(date +%Y%m%d-%H%M%S).dump"
docker compose exec -T database pg_dump -U postgres -d marketplacesync --format=custom > "$archivo.tmp"
docker compose exec -T database pg_restore --list < "$archivo.tmp" >/dev/null || { rm -f "$archivo.tmp"; fallar "El respaldo salió dañado."; }
mv "$archivo.tmp" "$archivo"
ls -1t respaldos/diario-*.dump | tail -n +15 | xargs -r rm -f
echo "✓ $(date '+%F %T') $archivo ($(du -h "$archivo" | cut -f1))"
