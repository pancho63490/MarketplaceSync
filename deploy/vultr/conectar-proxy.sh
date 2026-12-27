#!/bin/bash
# Agrega este dominio al Caddy que ya usa la otra app del servidor, sin reiniciarlo.
# Prueba la configuración antes de aplicarla y regresa a la anterior si la otra app deja de responder.
set -euo pipefail
. "$(dirname "$(readlink -f "$0")")/comun.sh"
caddy=$(caddy_existente); [ -n "$caddy" ] || fallar "No encontré el Caddy de la otra app."
dominio=$(valor DOMINIO); [ -n "$dominio" ] || fallar "Falta DOMINIO en .env."
linea='import /data/sitios/*.caddy'
archivo=$(docker inspect -f '{{range .Mounts}}{{if eq .Destination "/etc/caddy/Caddyfile"}}{{.Source}}{{end}}{{end}}' "$caddy")
[ -f "$archivo" ] || fallar "No encontré el Caddyfile de la otra app."
otro=$(docker exec "$caddy" printenv DOMINIO || true)
estado() { [ -z "$otro" ] || curl --noproxy '*' -ks -o /dev/null -m 15 -w '%{http_code}' --resolve "$otro:443:127.0.0.1" "https://$otro/" || true; }
en_caddy() { docker exec -i "$caddy" "$@"; }
aplicar() { en_caddy caddy reload --config "$1" --adapter caddyfile; }

antes=$(estado)
[ "$antes" != 000 ] || fallar "La otra app ($otro) no responde en este momento; no toqué nada. Revísala primero."
actual=$(en_caddy cat /etc/caddy/Caddyfile)
nuevo=$actual; grep -qxF "$linea" <<<"$actual" || nuevo+=$'\n\n'"# Otras apps de este servidor."$'\n'"$linea"
printf '%s\n' "$actual" | en_caddy sh -c 'cat > /tmp/Caddyfile.anterior'
printf '%s\n' "$nuevo" | en_caddy sh -c 'cat > /tmp/Caddyfile.nuevo'
printf '%s {\n\tencode gzip\n\treverse_proxy marketplacesync-app:10000\n}\n' "$dominio" |
  en_caddy sh -c 'mkdir -p /data/sitios && cat > /data/sitios/marketplacesync.caddy'
deshacer() {
  en_caddy rm -f /data/sitios/marketplacesync.caddy
  aplicar /tmp/Caddyfile.anterior || true
  fallar "$1 Dejé el Caddy de la otra app como estaba."
}
en_caddy caddy validate --config /tmp/Caddyfile.nuevo --adapter caddyfile >/dev/null 2>&1 || deshacer "La configuración no pasó la revisión."
aplicar /tmp/Caddyfile.nuevo || deshacer "Caddy no aceptó el cambio."
sleep 3
despues=$(estado)
[ "$antes" = "$despues" ] || deshacer "La otra app respondía «$antes» y ahora «$despues»."
if ! grep -qxF "$linea" "$archivo"; then
  mkdir -p respaldos; chmod 700 respaldos
  cp -p "$archivo" "respaldos/Caddyfile-$(date +%Y%m%d-%H%M%S)"
  printf '\n# Otras apps de este servidor.\n%s\n' "$linea" >> "$archivo"
fi
echo "✓ $dominio conectado. La otra app sigue respondiendo igual ($otro: $despues)."
