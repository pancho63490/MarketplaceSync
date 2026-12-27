#!/bin/bash
# Copia la base de Render a este servidor. Solo LEE de Render y se niega a escribir sobre una base con datos.
set -euo pipefail
. "$(dirname "$(readlink -f "$0")")/comun.sh"
[ -f .env ] || fallar "Primero corre: sudo SOLO_PREPARAR=1 ./instalar.sh tu-dominio"

echo "1) En Render, suspende el servicio web (Settings → Suspend). La base se queda encendida."
echo "   Dos copias prendidas a la vez se pelean la sesión de Mercado Libre y los mensajes de Telegram."
read -rp "   ¿Ya está suspendido? Escribe SI: " listo
[ "$listo" = SI ] || fallar "No se copió nada."
read -rsp "2) Pega la External Database URL de Render (no se verá): " ORIGEN; echo
[[ "$ORIGEN" =~ ^postgres(ql)?:// ]] || fallar "Esa no parece una dirección de PostgreSQL."
[[ "$ORIGEN" == *sslmode=* ]] || ORIGEN+="$([[ "$ORIGEN" == *\?* ]] && echo '&' || echo '?')sslmode=require"

esperar_base
[ "$(sql -c "select count(*) from information_schema.tables where table_schema='public'")" = 0 ] ||
  fallar "La base de este servidor ya tiene datos; no la toqué."

mkdir -p respaldos; chmod 700 respaldos
archivo="respaldos/render-$(date +%Y%m%d-%H%M%S).dump"
echo "Copiando…"
export ORIGEN
(umask 077; docker compose exec -T -e ORIGEN database sh -c 'pg_dump "$ORIGEN" --format=custom --no-owner --no-acl' > "$archivo") || fallar "No pude leer la base de Render. Revisa la dirección."
[ -s "$archivo" ] || fallar "La copia salió vacía."
docker compose exec -T database pg_restore -U postgres -d marketplacesync --no-owner --no-acl --single-transaction --exit-on-error < "$archivo" ||
  fallar "No se pudo restaurar; la base de este servidor quedó vacía. La copia está en $archivo"

contar() { cat <<'S'
select 'Usuarios', count(*) from "AspNetUsers" union all select 'Productos', count(*) from "Products" union all select 'SKU', count(*) from "ProductVariants"
union all select 'Publicaciones', count(*) from "MarketplacePublications" union all select 'Pedidos', count(*) from "SalesOrders" union all select 'Movimientos', count(*) from "InventoryMovements" order by 1;
S
}
aqui=$(contar | sql)
alla=$(contar | docker compose exec -T -e ORIGEN database sh -c 'psql "$ORIGEN" -Atq')
unset ORIGEN
echo "$aqui"
[ "$aqui" = "$alla" ] || fallar "Los totales no coinciden con Render. ¿Seguía prendido? No arranqué la app."

# Los botones de Telegram apuntaban a la dirección anterior.
sql -c "update \"NotificationSettings\" set \"PublicBaseUrl\" = 'https://$(valor DOMINIO)' where \"PublicBaseUrl\" is not null"
echo "✓ Copia completa y verificada ($archivo). Sigue: sudo ./instalar.sh"
