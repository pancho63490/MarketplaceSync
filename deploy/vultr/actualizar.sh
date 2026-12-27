#!/bin/bash
# Respalda, descarga la versión nueva de esta rama y la publica. En servidor compartido, manda antes la app desde la Mac. Si no compila, la actual sigue corriendo.
set -euo pipefail
. "$(dirname "$(readlink -f "$0")")/comun.sh"
./respaldar.sh
git pull --ff-only
compartido || docker compose build app
docker compose up -d
esperar_app
echo "✓ Actualizada: https://$(valor DOMINIO)"
