# Deployment

The repository supplies a Docker Compose development stack, application Dockerfiles, and a Kubernetes manifest/helper. These are starting points for deployment; they are not a complete production installation. See [setup](SETUP.md) for a local run and [configuration](CONFIGURATION.md) for settings.

## Docker Compose

From the repository root, prepare `.env` from `.env.example` without overwriting an existing file. Compose refuses to start until `.env` supplies `ASPNETCORE_ENVIRONMENT`, `DB_CONNECTION_STRING`, `POSTGRES_PASSWORD`, `JWT_SECRET_ACCESS`, and `JWT_SECRET_VERIFICATION`; no secret has a committed fallback. The `.env.example` values are development placeholders that the API refuses outside a development or test [environment](CONFIGURATION.md#environment-name). Then run:

```powershell
docker compose up --build -d
docker compose ps
docker compose logs -f backend event-indexer club-indexer clubpost-indexer media-worker security-history-worker
```

Compose provisions PostgreSQL with logical replication, Redis, Elasticsearch, Kafka, topic initialization, Kafka Connect, outbox connector registration, the API, frontend, and seven workers. Application containers use service DNS names. Browser-facing URLs must be reachable from the user's browser, rather than container-only hostnames.

The API listens on 8090 and applies migrations before serving normal traffic. A database connection or migration failure terminates startup. Review migrations and back up persistent data before upgrades; startup migration execution is part of the current implementation and must be accounted for when scaling API replicas. Keep seeding and auth seed-account bypass disabled outside controlled demos.

Named Compose volumes retain infrastructure state. `docker compose down` stops the stack without deleting them. Volume deletion is a deliberate data reset and should not be part of a routine upgrade or troubleshooting command.

## Built frontend and SSR

The supplied frontend Dockerfile launches `ng serve`. For built SSR serving, run from `frontend/` after installing dependencies and supplying the intended public build configuration:

```powershell
npm run generate:env
npm run build
npm run serve:ssr:frontend
```

The server entry is `dist/frontend/server/server.mjs`. Set `PORT` (default 3090), `API_PROXY_TARGET` (backend origin), and `NG_ALLOWED_HOSTS` (served hostnames). Optionally set `SSR_TRUSTED_PROXY_HOPS` (default 0) and `API_PROXY_MAX_BODY_BYTES` (default 6 MiB). The Express server serves the browser output, proxies `/api`, and tunnels API WebSockets. A production frontend image/process supervisor must run this built server; it is not provided by the current development Dockerfile.

Public environment values and frontend flags are baked into the build. Rebuild for changes to them. Set `NODE_ENV=production` during environment generation for the generated production flag. Changing runtime server variables does not regenerate the browser bundle.

## Production configuration and operations

- Set the environment name explicitly. An unset name is treated as production, which validates secrets at startup; see [production secrets](CONFIGURATION.md#production-secrets).
- Supply deployment-specific JWT signing secrets, a valid TOTP encryption key, a security-event identifier hash key (`Auth__SecurityEvents__IdentifierHashKey`, or `AUTH_SECURITY_EVENTS_HASH_KEY` under Compose), a recovery-code pepper (`Auth__RecoveryCodes__Pepper`, or `AUTH_RECOVERY_CODE_PEPPER`), provider credentials, and trusted proxy/CORS/host settings. Keep server secrets out of frontend build configuration and source control.
- Set the passkey relying party (`Auth__Passkeys__RelyingPartyId` and `Auth__Passkeys__Origins__0`, or `AUTH_PASSKEYS_RP_ID` and `AUTH_PASSKEYS_ORIGIN` under Compose) before users enroll, or rely on an https `FRONTEND_URL`. Changing the RP ID later orphans every registered passkey. See [passkeys](CONFIGURATION.md#passkeys).
- Terminate TLS through the chosen ingress/reverse proxy, and preserve cookies, authorization headers, and WebSocket upgrades. Trust only the frontend proxy in `ForwardedHeaders:KnownProxies` or `KnownNetworks`. Set `SSR_TRUSTED_PROXY_HOPS` on the SSR server to the number of trusted hops in front of it. See [forwarded headers](CONFIGURATION.md#forwarded-headers-and-trusted-proxies). `/api/hubs/clubs` also requires support for long-lived connections.
- Coordinate shared feature flags between the backend and frontend build. Verify flags absent from Compose mappings explicitly rather than assuming every backend option is forwarded.
- Provision persistent storage and backups for authoritative database data and the infrastructure state you intend to retain. Monitor database connectivity, connector state, Kafka consumer lag and DLQs, Elasticsearch updates, notification delivery, API error rates, and logs.
- Export auth metrics by setting `OTEL_EXPORTER_OTLP_ENDPOINT` (and `OTEL_RESOURCE_ATTRIBUTES=deployment.environment.name=<env>`) on the API, the security-history worker, and the email and SMS workers. Load the rules, alerts, and dashboard from `docker/monitoring/` into your Prometheus-compatible backend, or run the Compose `ops` profile. Keep alerts in observe mode until their baselines are reviewed. See [monitoring](operations/monitoring.md) and [ownership](operations/ownership.md).
- Rotate secrets with the procedures in [key rotation](operations/key-rotation.md). `JWT_SECRET_ACCESS_PREVIOUS` and `AUTH_TOTP_ENCRYPTION_KEYS_PREVIOUS` let JWT and TOTP keys overlap. Rolled out in the documented stages, a rotation or its rollback signs nobody out, even while replicas restart one at a time. Leave both empty outside a rotation.

Use `docker compose logs` for API and worker diagnostics. Query a documented read endpoint to check API behavior and test an actual search update and hub connection. There is no dedicated API health endpoint mapped in the current entry point. Empty SMTP/Twilio settings disable their consumers, and empty storage settings idle the media worker; a running worker container does not prove messages are being delivered. See individual [worker READMEs](../backend/README.md#workers).

## Blob storage

Images live in two containers in the storage account named by `AZURE_STORAGE_CONNECTION_STRING`:

| Container | Setting | Access | Holds |
| --- | --- | --- | --- |
| Public | `AZURE_STORAGE_CONTAINER_NAME` | Anonymous read for blobs | Every image the application serves |
| Quarantine | `AZURE_STORAGE_QUARANTINE_CONTAINER_NAME` (default `event-assets-quarantine`) | Private | Browser uploads that have not been validated yet |

**The API does not create containers.** Create both before deploying a version that includes quarantine. `storage.quarantine` is on by default, and presigned uploads fail until the quarantine container exists. Use the DevTasks command with a connection string allowed to create containers:

```powershell
dotnet run --project tools/Event.DevTasks/Event.DevTasks.csproj -- storage-provision
```

Or use the Azure CLI:

```powershell
az storage container create --name <public-container> --public-access blob --connection-string "<connection-string>"
az storage container create --name event-assets-quarantine --public-access off --connection-string "<connection-string>"
```

The command reports containers that already exist without changing them. It fails if the quarantine container allows anonymous access, because that would publish unvalidated uploads.

At startup, the API checks that the containers it needs exist. That is the public one, plus the quarantine one while `storage.quarantine` is on. For any that are missing it logs an error naming this command; it keeps running, since everything except images still works. Until the containers exist, avatar uploads and attaches return 503, "Image storage is not available right now", rather than a 500. A browser upload into a missing quarantine container is refused by Azure itself.

Nothing on the request path needs container-create rights any more. The app still signs upload URLs with the account key, though, so its connection string cannot be narrowed below account-key access yet.

Browsers upload directly to the quarantine container. The storage account's Blob service CORS rules must allow `PUT` from the frontend origin with the `x-ms-blob-type` and `Content-Type` headers. Those rules are set for the whole account, so a configuration that already allowed uploads to the public container covers quarantine as well.

The API's hourly quarantine reaper deletes uploads that were never attached. As defence in depth you can also add a lifecycle management rule that deletes blobs in the quarantine container more than two days after creation. That does not interfere with the application, because an upload older than 24 hours can no longer be attached.

The `mediaassets` migration runs at startup like every other migration. It backfills one `Legacy` asset per existing image URL, without touching the blobs themselves.

### Validating in media-worker

By default the API validates an attached upload inside the attach request. Setting `FEATURE_STORAGE_QUARANTINE_INLINE=false` hands that work to [media-worker](../backend/src/worker/media-worker/README.md) instead, which is what Compose does. To switch a deployment over:

1. Create the `MEDIA_VALIDATION_*` request, DLQ and status topics. Compose's `kafka-init` creates them.
2. Deploy media-worker with Kafka, `AZURE_STORAGE_CONNECTION_STRING`, and both container names. It never connects to PostgreSQL, so the `mediaassets` migration only has to have run on the API.
3. Set the flag to false on the API. The API then consumes the status topic and runs the reconciler.

A save waits up to ten seconds, once, for the worker's verdict on all of its images. Otherwise it returns 409, "still being checked", with error code `MEDIA_PROCESSING`, and the event editor attaches the image when it is ready. A request the broker does not accept within five seconds returns 503 instead. The asset stays Processing, and the API's reconciler re-drives it with backoff for as long as the upload can still be attached, 20 minutes. After that it releases the claim, and the reaper expires the upload at 24 hours. Watch the DLQ and the reconciler's log lines. A long outage loses no uploads, but users must upload again any image whose 20-minute window passed while the worker was down.

**To roll back to inline validation**, set `FEATURE_STORAGE_QUARANTINE_INLINE=true`. Assets the worker left Processing are released once their claim is five minutes old, by the next attach of the same upload or by the hourly quarantine reaper, and are then validated inline.

**To roll back quarantine**, set `FEATURE_STORAGE_QUARANTINE=false`. Uploads then go straight to the public container and are checked in place, exactly as before. Uploads issued while quarantine was on but not yet attached need to be uploaded again. The reaper keeps running and deletes what quarantine held.

### Account security history

The API writes each owner-visible security event to `security_history_outbox`. Debezium relays it to `eventxperience-security-history`, and the [security history worker](../backend/src/worker/security-history-worker/README.md) stores it and sends any alert. To roll it out:

1. Run the `accountsecurityevents` and `securityhistorydurability` migrations through the API. The worker never migrates; it waits until the table exists before consuming.
2. Create the security-history topic and its DLQ. Compose's `kafka-init` creates them.
3. Register the `security-history-outbox` Debezium connector (`docker/kafka-connect/security-history-outbox-connector.json`), routing to the same `SECURITY_HISTORY_TOPIC` the worker reads. Compose's `kafka-connect-init` registers it with the search connectors and substitutes the variable into the route. Registering the JSON by hand keeps the default topic.
4. Deploy the email worker before or with the API, because the API appends `SecurityAlert` to the email message types. An older email worker would dead-letter alerts.
5. Deploy the security history worker with Kafka, `DB_CONNECTION_STRING`, and `EMAIL_TOPIC`.

Recording never waits on the database or Kafka, so neither can fail a sign-in or account change. Once stored in the outbox, an entry survives a broker or connector outage and is relayed when both are back.
- Watch `auth.security_history.dropped` and `auth.security_history.store_failures` on the API.
- Watch the connector's status in Kafka Connect.
- Watch the worker's DLQ and its `security_history.alerts{outcome="failed"}`. To stop recording without removing anything, set `Auth__SecurityHistory__PublishEnabled=false`; existing entries stay readable until they expire. Deleting an account deletes its history through the foreign key.

## Kubernetes assets and gaps

[`eventxperience.yml`](../eventxperience.yml) supplies namespace, service, deployment, and storage resources for a local cluster. [`bin/k8.ps1`](../bin/k8.ps1), exposed by `.\app.ps1 k8`, builds local images, applies the manifest, waits for core deployments, and starts port forwarding. It builds for `linux/arm64` and assumes those image tags are available to the target cluster; it does not publish them to a registry.

The manifest commits no secret values and sets `ASPNETCORE_ENVIRONMENT=Production` on the API. Before applying it, create the `backend-secrets` Secret and the `backend-config` ConfigMap it references, using the `kubectl create` commands in the manifest's header comment. The API refuses to start if either is missing or holds a placeholder.

Review and adapt these assets before using them: the helper does not build the SMS, media, or security history worker images, the manifest has no media or security history worker deployment, the manifest lacks the club indexer and the Compose Kafka Connect/outbox initialization path, worker provider credentials are empty, and frontend production SSR packaging and ingress/TLS are not supplied. Do not assume Kubernetes has functional parity with Compose. Complete image delivery, secret management, persistent storage, connector/topic provisioning, rollout probes, and infrastructure security for the intended environment as a separate implementation task.
