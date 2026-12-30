# Deploying ACE Education

ACE's production domain has not been decided in this code. Every `CHANGE-ME.invalid` is a placeholder:
the API will not start in Production, and the frontend image will not build, while one remains.

## 0. The current server (26 December 2026)

One Hetzner server runs everything from `/opt/ace` (`deploy/server/` in this folder is the source of those
files; values and passwords are in `/opt/ace/.env`). The addresses use `sslip.io`, a free service that turns
the server's IP into a name, until ACE chooses a domain.

| Address | What it is |
|---|---|
| `https://ace.204-168-175-104.sslip.io` | website and portals |
| `https://api.204-168-175-104.sslip.io` | API |
| `https://jenkins.204-168-175-104.sslip.io` | Jenkins: jobs `ace-backend`, `ace-frontend` |
| `https://proxy.204-168-175-104.sslip.io` | Nginx Proxy Manager: addresses and certificates |
| `https://db.204-168-175-104.sslip.io` | pgAdmin |
| `https://monitor.204-168-175-104.sslip.io` | Beszel: CPU, memory, disk and container use |

- **Send an update:** run `deploy-ace.cmd` in the project folder. Jenkins starts within two minutes, runs the
  tests, builds and deploys. If the new version does not start, the previous one is put back.
- **Backup:** `/etc/cron.d/ace` (from `deploy/server/cron-ace`) saves the database and the uploaded files to `/var/backups/postgres`
  at 02:00 India time. They are on the same server, so copy them somewhere else too.
- **Restore:** `cd /opt/ace && docker compose exec -T postgres sh -c 'pg_restore -U "$POSTGRES_USER" -d ace --clean --if-exists' < FILE.dump`
- **Change to a real domain:** point its DNS names at the server, change the `*_HOST` values in `/opt/ace/.env`,
  add the names and a certificate in Nginx Proxy Manager, run `docker compose up -d` in `/opt/ace`, then build
  both Jenkins jobs again.
- **Server Monitoring page** in the admin portal: numbers come from Prometheus, set up in `deploy/server/metrics/`.
  Restart buttons and logs stay hidden there because the app has no login to its own server; use Jenkins or SSH.
- Only ports 22, 80 and 443 are open. Jenkins can control the whole server: keep its password private.

Sections 1 to 5 below describe a manual installation on another server.

## 1. Choose addresses and set DNS

| Name (example only) | Points to | Used for |
|---|---|---|
| `PORTAL_HOST` | server IPv4 (A) / IPv6 (AAAA) | website and portals |
| `API_HOST` | same server | API and SignalR (WebSockets must be on) |
| `JITSI_HOST` | the Jitsi server, if Jitsi is used | live classrooms |

For email also add the SPF, DKIM and DMARC records your mail provider gives you.

## 2. Server

Hetzner Cloud, 2 vCPU (4 GB RAM recommended), Ubuntu 24.04. This runs PostgreSQL, the API and the
frontend. It does **not** run Jitsi or recording; use a separate server, or let teachers add their own meeting link to each class.

- Install Docker Engine and the compose plugin. Add 2 GB swap (image builds need it).
- Firewall: allow only 22, 80, 443. Docker bypasses `ufw`, so use the Hetzner Cloud Firewall
  (this also keeps port 5288 private). If the proxy runs directly on this server, also set
  `API_BIND_ADDRESS=127.0.0.1` in `.env` (not when the proxy is itself a container).
- Run an HTTPS reverse proxy (Caddy, nginx or Nginx Proxy Manager): `API_HOST` to port 5288,
  `PORTAL_HOST` to the frontend container. HTTPS is required.

## 3. Backend values

Create `.env` next to `docker-compose.prod.yml` (`chmod 600`, never commit it):

| Variable | Value |
|---|---|
| `POSTGRES_USER`, `POSTGRES_PASSWORD` | database login, long random password |
| `JWT_SIGNING_KEY` | random, at least 32 bytes (`openssl rand -base64 48`). Keep it: changing it signs everyone out |
| `SEED_ADMIN_EMAIL` | first admin's email |
| `SEED_ADMIN_PIN` | 4 digits, not 1234, a repeat or a sequence |
| `PINVAULT_KEY` | optional, 32+ random characters; read the warning below first |
| `PORTAL_ORIGIN` | `https://PORTAL_HOST` (no trailing slash) |
| `API_ORIGIN` | `https://API_HOST` |
| `STORAGE_PROVIDER` | `Local` (files on this server) or `S3` |
| `STORAGE_S3_ENDPOINT`, `_ACCESS_KEY`, `_SECRET_KEY`, `_BUCKET_NAME` | only for `S3` |

Compose turns these into `Frontend__BaseUrl`, `Api__BaseUrl` and `Cors__AllowedOrigins__0/1`. If you run
the API without compose, set those yourself (and `ConnectionStrings__AceDb`, `Jwt__SigningKey`,
`Seed__AdminEmail`, `Seed__AdminPin`).

The admin PIN is applied only when the admin account is first created. Change it after signing in
(account menu, Change PIN). If it is lost, set `Seed__ResetAdminPin=true` and a new `Seed__AdminPin`
(`SEED_RESET_ADMIN_PIN` and `SEED_ADMIN_PIN` with compose), restart once, then remove the reset setting.

**`PinVault__Key`: set it before the first start, or leave it out.** It encrypts the PINs staff can view
again and the saved WhatsApp secrets. Without it a key is made from `Jwt__SigningKey`. Adding,
changing or removing it on a live system (or changing the JWT key when it is not set) makes all of those
unreadable: people can still sign in, but staff must reset a PIN to view it, and
the WhatsApp app secret and verify token must be entered again.

Optional: `Jibri__AllowedIps` (Jitsi recording server addresses), `Monitoring__*` (below).

Internal names such as the `ace` database and `iucs.ace` namespaces are never shown to
users and are kept so existing data and backups keep working.

## 4. Frontend values

| File | Set |
|---|---|
| `.env.production` | `VITE_API_BASE_URL=https://API_HOST`, `VITE_JITSI_DOMAIN=JITSI_HOST` (bare host) |
| `nginx.conf` | both `Permissions-Policy` lines: replace `https://jitsi.CHANGE-ME.invalid` with `https://JITSI_HOST` |
| `nginx.conf` | `$csp_api`, `$csp_jitsi`, `$csp_storage` (bare hosts; comments in the file explain each) |
| `.env.uat` | only if you run a UAT site (`--build-arg BUILD_MODE=uat`) |

No Jitsi (teachers' own meeting links only)? Use `PORTAL_HOST` for all Jitsi values.

The Content-Security-Policy in `nginx.conf` only reports for now: it blocks nothing. The steps to test and
enforce it are in that file.

## 5. Start

```bash
# backend folder
docker compose -f docker-compose.prod.yml up -d --build
docker compose -f docker-compose.prod.yml logs -f api   # a missing value is named here

# frontend folder
docker build -t ace-frontend . && docker run -d --restart unless-stopped -p 8080:80 --name ace-frontend ace-frontend
```

The `Jenkinsfile`s are for the server in section 0 and expect `/opt/ace` and its `.env`.

## 6. After first sign-in

1. Change the admin PIN.
2. Settings: organisation domain, support email and phone.
3. Settings, Integrations: SMTP email (sender must match your domain), Razorpay or Cashfree, WhatsApp.
   Until a payment gateway is configured, online payment links are refused in Production.
4. ACE must review the draft Terms at `/terms` (`src/content/terms.ts` in the frontend).

## 7. Before launch: checklist

Money

- [ ] Razorpay dashboard, Webhooks: address `https://API_HOST/api/payments/webhook/razorpay`, events
      `order.paid`, `payment_link.paid`, `payment_link.expired`, `payment_link.cancelled`. The secret there
      is the same as `webhookSecret` in Settings, Integrations; without it every webhook is rejected.
- [ ] Razorpay dashboard: automatic capture is on. A payment only authorised is not marked paid.
- [ ] One real test payment: the invoice turns paid, a receipt appears, then refund it.
- [ ] Cashfree, if used: test a payment and a refund in its sandbox first.
- [ ] Existing data: review refunds whose id starts with `SIM-REFUND-`. No money was returned for these.
- [ ] Existing data: review recent audit entries containing `lateSuccessOnSupersededTransaction`. The family
      paid on an older link and may have paid twice.

Deploying

- [ ] Deploy before 13:30 IST. Payment reminders go out once a day from then; an API started
      later that day may send them within minutes, before anyone has checked the settings.
- [ ] The API port (5288) is reachable only by the proxy: test it from outside.
- [ ] A backup has been made and restored once (next section).

Secrets and handover

- [ ] Change every database password that was ever committed to the code, on the database server too.
- [ ] Hand over a fresh copy of the code without the old git history, which still holds old secrets.

## 8. Daily database backup

```bash
chmod +x scripts/pg_backup.sh
sudo scripts/pg_backup.sh          # test once
sudo crontab -e                    # then add:
30 20 * * * /opt/ace/ace-education-backend/scripts/pg_backup.sh >> /var/log/pg_backup.log 2>&1
```

20:30 UTC is 02:00 IST. Files go to `/var/backups/postgres` and are kept 14 days. Copy them off the
server (for example `rclone` to object storage), include the `ace_uploads` volume if storage is
`Local`, and test a restore.

To list and download backups on the Monitoring page, set (SSH access to this server):
`Monitoring__Servers__0__Name=App / API`, `__Hostname`, `__SshHost`, `__SshPort`, `__SshUsername`,
`__SshPassword`. This gives the API SSH access to its own host, so leave it unset if you don't need it.
