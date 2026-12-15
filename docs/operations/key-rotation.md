# Key and secret rotation

How to rotate each auth-related secret, what it breaks, how to roll it back, and how to verify it without touching unrelated secrets. The security lead owns rotations (see [ownership](ownership.md)). Rotate on schedule during the [quarterly review](review-checklist.md), and at once if a secret may have leaked.

Every secret is a deployment environment variable. Generate new values on a trusted machine, store them only in the secret store, and never paste them into tickets, chat, or incident records. Record **that** a rotation happened, when, and the new key id where one exists, never the value.

## Summary

| Secret | Overlap supported | Rotation breaks | Rollback |
| --- | --- | --- | --- |
| `JWT_SECRET_ACCESS` | Yes, through `JWT_SECRET_ACCESS_PREVIOUS`, in [three stages](#staged-rollout) | Nothing while both keys are known to every replica | Swap the two values |
| `AUTH_TOTP_ENCRYPTION_KEY` | Yes, through `AUTH_TOTP_ENCRYPTION_KEYS_PREVIOUS` and the re-encryption sweep, in [three stages](#staged-rollout) | Nothing while both keys are known to every replica | Swap the two values; the sweep moves secrets back |
| `GOOGLE_CLIENT_SECRET` | Yes, at Google, which allows two active client secrets | Nothing | Re-enable the old secret at Google and redeploy it |
| `JWT_SECRET_VERIFICATION` | No | Codes, links, and step-up proofs in flight (minutes) | Restore the old value; anything issued under the new one is lost |
| `Auth__RecoveryCodes__Pepper` | No | Every stored recovery code | Restore the old value before users regenerate |
| `Auth__SecurityEvents__IdentifierHashKey` | No | Correlation of event hashes across the change | Restore the old value |
| SMTP, Twilio, Stripe, and Azure storage credentials | At the provider | Delivery or payments during the switch | Re-enable the old credential at the provider |
| Data Protection key ring (Redis `DataProtection-Keys`) | Yes, automatically: a new key every 90 days, old keys kept | Nothing on schedule; deleting keys refuses outstanding CSRF tokens once, which clients recover from | Restore the Redis list from backup |

## Staged rollout

API replicas restart one at a time, so during a deployment some run the new configuration and some the old. A key must therefore be **known** to every replica before any replica starts **using** it:
- a JWT signed with a new key on one replica would be refused by a replica that does not have the key yet;
- a TOTP secret re-encrypted by one replica could not be decrypted by a replica that does not have the key yet.

Both key rings rotate in three deployments, and each deployment is safe to roll out gradually:

| Stage | Active key | Previous keys | Purpose |
| --- | --- | --- | --- |
| 1. Distribute | old | new | Every replica learns the new key. Nothing signs or encrypts with it yet. |
| 2. Promote | new | old | Replicas start using the new key. Every replica already knows both keys, whichever stage it is on. |
| 3. Retire | new | (none) | Drop the old key once nothing still needs it. |

Rollback is the same rule in reverse. From stage 2, swap the values back to stage 1. Every replica knows both keys, so this is safe to roll out gradually. From stage 3, first redeploy stage 2.

## Access-token signing key (`JWT_SECRET_ACCESS`)

Access tokens are HS256 JWTs that live 15 minutes. Each carries a `kid` naming its signing key. Refresh tokens, sessions, and verification proofs do not depend on this key, so rotating it leaves every session intact. See [access-token signing keys](../CONFIGURATION.md#access-token-signing-keys).

**Rotate:**

1. Generate a new key of at least 32 bytes, for example with `openssl rand -base64 48`.
2. **Distribute:** deploy `JWT_SECRET_ACCESS=<old>` and `JWT_SECRET_ACCESS_PREVIOUS=<new>`. Wait until every API replica runs this configuration.
3. **Promote:** deploy `JWT_SECRET_ACCESS=<new>` and `JWT_SECRET_ACCESS_PREVIOUS=<old>`. Verify:
   - a token issued before the deploy still works on `GET /api/auth/me`;
   - a new sign-in's access token has the new `kid` in its header. The kid is base64url of the first 8 bytes of SHA-256 of the key; compare it with the token header, never the key;
   - `AuthFaultRate` and the **Sign-in outcomes** row stay flat.
4. **Retire:** once every replica is promoted and at least 16 minutes (token lifetime plus clock skew) have passed since the last one was, deploy with `JWT_SECRET_ACCESS_PREVIOUS` removed.

**Roll back:** from stage 2, deploy the stage 1 values (`JWT_SECRET_ACCESS=<old>`, `JWT_SECRET_ACCESS_PREVIOUS=<new>`). Tokens signed by either key keep working on every replica. From stage 3, redeploy stage 2 first.

**Suspected leak:** skip the overlap. Deploy the new key **without** a previous key. Each replica refuses tokens signed by the leaked key as soon as it restarts. Clients refresh transparently, because refresh does not depend on this key; API clients see one 401. While the deployment rolls out, a token signed by an updated replica fails on an old one, and the client refreshes again. Then rotate `JWT_SECRET_VERIFICATION` if it was exposed too.

## TOTP encryption key (`AUTH_TOTP_ENCRYPTION_KEY`)

TOTP shared secrets are encrypted at rest with AES-256-GCM. Each stored secret names the key that encrypted it (`v2:{kid}:...`); secrets from before key ids are `v1:...`. See [TOTP secret encryption](../CONFIGURATION.md#totp-secret-encryption).

While any previous key is configured, every replica runs a sweep at startup and then hourly. The sweep re-encrypts stored secrets under **its** active key, in batches, with conditional updates. That is why the new key must reach every replica before any replica makes it active: the first promoted replica rewrites the shared rows at once.

**Rotate:**

1. Generate a new key: `openssl rand -base64 32`, which must decode to exactly 32 bytes.
2. **Distribute:** deploy `AUTH_TOTP_ENCRYPTION_KEY=<old>` and `AUTH_TOTP_ENCRYPTION_KEYS_PREVIOUS=<new>`. Wait until every API replica runs this configuration. The sweep keeps secrets under the old key; at most it rewrites legacy `v1` secrets into `v2` under the old key.
3. **Promote:** deploy `AUTH_TOTP_ENCRYPTION_KEY=<new>` and `AUTH_TOTP_ENCRYPTION_KEYS_PREVIOUS=<old>`.
   - New enrollments use the new key, and the sweep moves existing secrets under it.
   - Replicas not yet promoted can still decrypt both.
   - Watch the log for `[TotpKeyRotation]`. It reports how many secrets were re-encrypted, changed concurrently, could not be decrypted, and remain under a previous key, and never logs a secret.
4. Verify:
   - a user with TOTP, such as a test account, can still sign in with a TOTP code;
   - in the database, `SELECT count(*) FROM "TotpMfaEnrollments" WHERE "EncryptedSecret" NOT LIKE 'v2:<new kid>:%'` reaches 0. The new kid is base64url of the first 8 bytes of SHA-256 of the decoded key bytes, and the `[TotpKeyRotation]` log line prints it.
5. **Retire:** only once every replica is promoted and the log reports **0 remaining and 0 undecryptable**, deploy with `AUTH_TOTP_ENCRYPTION_KEYS_PREVIOUS` removed. Removing it earlier makes the remaining users' TOTP fail closed: they cannot verify TOTP until the key is restored.

**Roll back:** from stage 2, deploy the stage 1 values (`AUTH_TOTP_ENCRYPTION_KEY=<old>`, `AUTH_TOTP_ENCRYPTION_KEYS_PREVIOUS=<new>`). Every replica can decrypt both keys throughout, and the sweep moves secrets back under the old key. From stage 3, redeploy stage 2 first.

**Undecryptable secrets** are secrets that no configured key opens, for example because an older key was removed too early. Restore that key as a previous key; the sweep then re-encrypts them. If the key is lost, those users must remove TOTP and enroll again, using a recovery code or another factor to sign in.

## Verification secret (`JWT_SECRET_VERIFICATION`)

This is an HMAC key, not a JWT key. It protects emailed verification codes, MFA enrollment proofs, and session step-up code hashes, all of which live for minutes. There is no overlap. After a rotation, codes and links issued before it fail, and users request new ones; stored step-up proofs stop matching, so users step up again. Rotate it in a quiet period. Roll back by restoring the old value, which fails anything issued in between in the same way.

## Recovery-code pepper (`Auth__RecoveryCodes__Pepper`)

The pepper is part of every recovery code's Argon2id hash and selector. Changing it invalidates **every** stored recovery code. Rotate it only if it may have leaked. Then tell every user with recovery codes to regenerate them from **Account > Security**, because their stored codes stop working even though the page still counts them. Keep the old value in the secret store's history, so you can roll back before users regenerate.

## Security-event identifier hash key (`Auth__SecurityEvents__IdentifierHashKey`)

The key behind `TargetHash` and `SourceIpHash` in the event log. Rotating it breaks correlation between hashes made before and after the change, and nothing else. It takes effect on restart. Rotate it if it may have leaked, and note the time in the event log's retention record, so investigations know where correlation breaks.

## Data Protection key ring

ASP.NET Core Data Protection protects the antiforgery (CSRF) tokens. Its key ring is the Redis list `DataProtection-Keys`, shared by every API replica under the application name `event-api`. There is no environment variable to rotate.

- **Scheduled rotation is automatic.** Each key is used for 90 days. A new key is created and propagated before the old one expires, and old keys stay in the list so tokens they protected still validate. No action is needed.
- **Backup.** The list lives in Redis, so Redis needs persistence (RDB or AOF on a durable volume) and must not evict it: use `maxmemory-policy noeviction` or a `volatile-*` policy, because the list has no expiry. The Compose Redis keeps RDB snapshots on its `redis_data` volume. The Kubernetes manifest's Redis has no volume, so its key ring does not survive a Redis restart.
- **Losing the keys** (a Redis flush, or a restart without persistence) does not sign anyone out. The next API request with an old CSRF token is refused with `CSRF_VALIDATION_FAILED`. The browser client then fetches a new token and retries once, and the API creates a new key automatically. Only CSRF tokens depend on this key ring: sessions, refresh tokens, and JWTs do not.
- **Redis unavailable.** The key ring fails closed. While a replica cannot reach Redis it cannot issue or validate CSRF tokens, so sign-in and other CSRF-protected requests fail until Redis returns. A replica never falls back to keys that other replicas cannot read. A replica that started without Redis picks up the connection when its background reconnect succeeds.
- **Suspected leak.** The keys are stored unencrypted in Redis, so protect Redis access as you would a secret. To invalidate every outstanding CSRF token, run `DEL DataProtection-Keys` (in each Redis database the API uses), then restart the API replicas so they stop using cached keys. Clients recover with one retry.
- **Do not change** the application name `event-api`. That invalidates every outstanding token in the same way as deleting the keys.

## Provider and integration secrets

- **Google client secret (`GOOGLE_CLIENT_SECRET`):** in Google Cloud Console, add a second client secret for the OAuth client and deploy it. Confirm Google sign-in works (the **Sign-in outcomes** row by method `google`), then disable the old secret. To roll back, re-enable the old secret and deploy it. Microsoft and Apple sign-in validate signed tokens against published keys and hold no secret here.
- **SMTP (`EMAIL_USER`, `EMAIL_PASSWORD`) and Twilio (`TWILIO_*`):** create the new credential at the provider, deploy it to the email or SMS worker, and confirm the **Recovery and MFA delivery** row shows `sent` deliveries. Then revoke the old one. A failed switch shows up as `AuthMfaDeliveryFailures`.
- **Stripe webhook secret (`STRIPE_WEBHOOK_SECRET`):** Stripe lets an endpoint secret be rolled with an overlap period. Deploy the new secret within it.
- **Azure storage connection string:** rotate the account key that is not in use, deploy the connection string for it, then rotate the other.

## Rehearsal

Rehearse each quarter in a non-production stack, and before any planned production rotation. Record it in the [drill log](drill-log.md).

1. Sign in, and keep the access token.
2. Rotate `JWT_SECRET_ACCESS` through the [stages](#staged-rollout). Restart the API at each one; with several replicas, restart them one at a time and keep signing in and calling `GET /api/auth/me` across replicas as you go. After promotion, the kept token still works, and a new sign-in's token carries the new `kid`.
3. Roll back by swapping the values, and restart. Both tokens work.
4. Remove the previous key, and restart. The token signed by the removed key is refused with 401; the session's refresh still works.
5. Enroll TOTP on a test account. Rotate `AUTH_TOTP_ENCRYPTION_KEY` through the same stages. After promotion, the `[TotpKeyRotation]` log reports the secret re-encrypted, and TOTP sign-in and step-up still accept a code on every replica.
6. Roll back by swapping, and restart. The secret moves back, and TOTP still works.
7. Confirm nothing else changed: existing sessions and refresh tokens, recovery codes, and the event hashes for a known test username are the same as before.
8. Key ring: sign in in a browser and restart every API replica. Then make a change, such as a profile edit. It succeeds without signing you out. With two replicas, a CSRF token fetched from one is accepted by the other. Then `DEL DataProtection-Keys`, restart the replicas, and make another change. It still succeeds: the browser retries once with a new token, visible as a 400 followed by a successful retry in the network log.
