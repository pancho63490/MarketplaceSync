#!/bin/bash
# En tu Mac: baja el respaldo más reciente del servidor y comprueba que llegó completo.  Uso: bash traer-respaldo.sh root@IP
set -euo pipefail
servidor="${1:?Escribe el servidor. Ejemplo: bash traer-respaldo.sh root@64.177.90.15}"
destino="${2:-$HOME/Documents/Respaldos MarketplaceSync}"
carpeta=/opt/marketplacesync/deploy/vultr/respaldos
mkdir -p "$destino"; chmod 700 "$destino"

# Una sola conexión: el nombre y la huella en la primera línea, y después el archivo.
temporal=$(mktemp)
ssh "$servidor" "set -e; cd $carpeta; f=\$(ls -1t *.dump | head -1); echo \"\$f \$(sha256sum \"\$f\" | cut -d' ' -f1)\"; cat \"\$f\"" > "$temporal" ||
  { echo "✗ No pude leer el respaldo del servidor." >&2; exit 1; }
IFS=' ' read -r nombre huella < <(head -n 1 "$temporal") || true
[[ "$nombre" =~ ^[A-Za-z0-9._-]+\.dump$ && ${#huella} = 64 ]] || { echo "✗ No hay respaldos en el servidor. Corre ./respaldar.sh allá." >&2; exit 1; }

# Se comprueba antes de guardarlo: nunca queda un respaldo a medias en la carpeta.
[ "$(tail -n +2 "$temporal" | shasum -a 256 | cut -d' ' -f1)" = "$huella" ] || { echo "✗ Llegó incompleto. Intenta otra vez." >&2; exit 1; }
tail -n +2 "$temporal" > "$destino/$nombre"
chmod 600 "$destino/$nombre"
: > "$temporal"
echo "✓ Guardado en $destino/$nombre"
