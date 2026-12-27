# shellcheck shell=bash
# Funciones compartidas por los scripts de esta carpeta.
cd "$(dirname "$(readlink -f "${BASH_SOURCE[1]}")")" || exit 1
fallar() { echo "✗ $*" >&2; exit 1; }
valor() { sed -n "s/^$1=//p" .env | tail -1; }
sql() { docker compose exec -T database psql -U postgres -d marketplacesync -v ON_ERROR_STOP=1 -Atq "$@"; }
# Contenedor de Caddy de otra app que ya atiende los puertos 80 y 443 (vacío si no hay).
caddy_existente() {
  command -v docker >/dev/null || return 0
  local id
  for id in $(docker ps -q --filter publish=443); do
    [ "$(docker inspect -f '{{index .Config.Labels "com.docker.compose.project"}}' "$id")" != marketplacesync ] || continue
    ! docker exec "$id" caddy version >/dev/null 2>&1 || { echo "$id"; return; }
  done
}
compartido() { [ -n "$(valor RED_PROXY)" ]; }
# Llave que cifra los accesos guardados. Vive solo en .env, fuera de la base y de los respaldos.
asegurar_clave() { [ -n "$(valor CLAVE_CIFRADO)" ] || printf 'CLAVE_CIFRADO=%s\n' "$(openssl rand -base64 32)" >> .env; }
esperar_base() {
  docker compose up -d database || fallar "No arrancó la base de datos."
  for _ in $(seq 60); do docker compose exec -T database pg_isready -U postgres -d marketplacesync >/dev/null 2>&1 && return; sleep 2; done
  fallar "La base de datos no respondió."
}
esperar_app() {
  for _ in $(seq 60); do
    curl -fs -o /dev/null "http://127.0.0.1:$(p=$(valor PUERTO_LOCAL); echo "${p:-8090}")/Account/Login" && return
    sleep 3
  done
  docker compose logs --tail 40 app; fallar "La app no respondió. Arriba está el motivo."
}
