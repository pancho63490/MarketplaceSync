# MarketplaceSync en tu servidor de Vultr

Necesitas: Ubuntu 22.04 o más nuevo, 2 GB de memoria recomendados, y un dominio con un registro **A** que apunte a la IP del servidor. En el firewall abre solo 22, 80 y 443.

## Mudarte desde Render

1. En el servidor, descarga el proyecto:
   ```bash
   sudo git clone -b fix/estabilizacion-p0-p1 https://github.com/pancho63490/MarketplaceSync.git /opt/marketplacesync
   ```
2. Desde tu Mac, manda tu lista de variables (no pasa por GitHub):
   ```bash
   scp ~/Downloads/MarketplaceSync.env root@IP_DEL_SERVIDOR:/opt/marketplacesync/deploy/vultr/app.env
   ```
   Sirve tal cual: el dominio, la base de datos y `MercadoLibre__RedirectUri` los reemplaza `compose.yaml`. `Admin__MigrationKey` y `DATABASE_URL` ya no se usan y puedes borrarlas.
3. Prepara el servidor sin arrancar la app:
   ```bash
   cd /opt/marketplacesync/deploy/vultr
   sudo SOLO_PREPARAR=1 ./instalar.sh app.tudominio.com
   ```
4. Copia tus datos. Pide suspender el servicio de Render y la **External Database URL** (la que termina en `.render.com`; la interna no funciona fuera de Render):
   ```bash
   sudo ./migrar-desde-render.sh
   ```
5. Arranca:
   ```bash
   sudo ./instalar.sh
   ```
6. Cambia las direcciones registradas:
   - Mercado Libre Developers → redirección: `https://app.tudominio.com/MercadoLibre/Callback`
   - Mercado Libre Developers → notificaciones: `https://app.tudominio.com/MercadoLibre/Notifications`
   - eBay Developers → eliminación de cuentas: `https://app.tudominio.com/Ebay/MarketplaceAccountDeletion`
7. Entra, revisa tus pedidos y publicaciones, y manda `/estado` al bot. Conserva Render suspendido unos días. **No enciendas las dos copias a la vez.**

Para volver atrás: `sudo docker compose stop app` aquí y reactiva el servicio en Render. Lo que haya cambiado después de la copia no estará allá.

## Uso diario

| Para | Comando (en `/opt/marketplacesync/deploy/vultr`) |
|---|---|
| Ver qué pasa | `sudo docker compose logs --tail 100 app` |
| Cambiar una variable | edita `app.env` y corre `sudo docker compose up -d app` |
| Respaldar ahora | `sudo ./respaldar.sh` (también corre solo cada día; guarda 14) |
| Actualizar | `sudo ./actualizar.sh` |
| Recuperar contraseña | agrega `PasswordRecovery__Email` en `app.env`, corre `sudo docker compose up -d app` y busca `RECUPERAR CONTRASEÑA` en los registros |

Los respaldos quedan en el mismo servidor: activa también los respaldos automáticos de Vultr o copia la carpeta `respaldos` a otro lado.
