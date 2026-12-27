#!/bin/bash
# Prepara el servidor. Se puede correr varias veces sin perder datos.  Uso: sudo ./instalar.sh app.midominio.com
set -euo pipefail
. "$(dirname "$(readlink -f "$0")")/comun.sh"
[ "$(id -u)" = 0 ] || fallar "Córrelo con sudo."

if [ ! -f .env ]; then
  dominio="${1:-}"
  [[ "$dominio" =~ ^([a-z0-9]([a-z0-9-]*[a-z0-9])?\.)+[a-z]{2,}$ ]] || fallar "Escribe tu dominio sin https://. Ejemplo: sudo ./instalar.sh app.midominio.com"
  perfil=caddy; red=""
  caddy=$(caddy_existente)
  if [ -n "$caddy" ]; then
    perfil=""
    red=$(docker inspect -f '{{range $n, $_ := .NetworkSettings.Networks}}{{println $n}}{{end}}' "$caddy" | head -1)
    [ -n "$red" ] || fallar "No encontré la red del Caddy que ya está en este servidor."
    echo "Este servidor ya tiene otra app con Caddy: MarketplaceSync entrará por ese mismo Caddy, con memoria limitada."
  elif command -v ss >/dev/null && ss -ltnH '( sport = :80 or sport = :443 )' | grep -q .; then
    perfil=""
    echo "! El puerto 80 o 443 ya lo usa otro programa: no instalo Caddy para no afectarlo. Hay que apuntar tu Nginx a 127.0.0.1:8090."
  fi
  umask 077
  printf 'DOMINIO=%s\nPOSTGRES_PASSWORD=%s\nPUERTO_LOCAL=8090\nCOMPOSE_PROFILES=%s\n' "$dominio" "$(openssl rand -hex 24)" "$perfil" > .env
  [ -z "$red" ] || printf 'RED_PROXY=%s\nCOMPOSE_FILE=compose.yaml:compose.compartido.yaml\n' "$red" >> .env
fi

if [ ! -f app.env ]; then
  cp app.env.example app.env; chmod 600 app.env
  fallar "Creé app.env vacío. Pon tus llaves (nano app.env) y vuelve a correr este comando."
fi
chmod 600 app.env .env
asegurar_clave
for llave in MercadoLibre__ClientId MercadoLibre__ClientSecret; do
  grep -qE "^$llave=.+" app.env || fallar "Falta $llave en app.env."
done

if ! docker compose version >/dev/null 2>&1; then
  echo "Instalando Docker…"
  apt-get update -q && apt-get install -yq docker.io docker-compose-v2 docker-buildx || fallar "No pude instalar Docker. Este script es para Ubuntu 22.04 o más nuevo."
  systemctl enable --now docker
fi

if compartido; then
  docker image inspect marketplacesync:servidor >/dev/null 2>&1 ||
    fallar "Falta la app compilada. Mándala desde tu Mac (LEEME.md, «Servidor compartido») y repite este comando."
  docker compose config -q
else
  if [ "$(free -m | awk '/^Mem/{m=$2} /^Swap/{s=$2} END{print m+s}')" -lt 2500 ]; then
    echo "! El servidor tiene poca memoria y compilar puede fallar. Si pasa, agrega 2 GB de swap y repite."
  fi

  echo "Compilando la app (varios minutos la primera vez)…"
  docker compose build app
fi
if [ "${SOLO_PREPARAR:-}" = 1 ]; then
  echo "✓ Preparado, sin arrancar. Sigue: sudo ./migrar-desde-render.sh"; exit 0
fi
docker compose up -d
esperar_app
! compartido || ./conectar-proxy.sh
echo "0 9 * * * root $PWD/respaldar.sh >> /var/log/marketplacesync-respaldo.log 2>&1" > /etc/cron.d/marketplacesync
echo "✓ Lista: https://$(valor DOMINIO)"
