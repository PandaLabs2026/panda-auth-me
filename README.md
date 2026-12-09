# panda-auth-me

**PandaAuth by Panda Labs** · [简体中文](README.zh-CN.md)

**Official page [pandalabs.cc](https://pandalabs.cc/products/panda-auth/)** · Chinese site [pandalabs.cn](https://pandalabs.cn/products/panda-auth/) · [PandaLabs product suite](https://pandalabs.cc/products/)

> The PandaAuth suite is currently in **Community Preview 0.2.0-preview.1** — deployed in production and open to early community users. The stable Community Release 1.0.0 has not shipped yet. Access is by invitation or request.

## Responsibility and boundaries

PandaAuth's end-user account center uses a .NET 10 BFF, OpenIddict.Client 7.7.0 and React 19. It references sibling [panda-auth-share](https://github.com/PandaLabs2026/panda-auth-share) and acts as Server's first-party `me-web` client. Production path: `/me`; binding: 127.0.0.1:9007.

The frontend is based on [panda-webapp-template](https://github.com/PandaLabs2026/panda-webapp-template) (first adopted at v0.5.2, 2026-10-16): canonical template files (`ui/`, `patterns/`, `lib/i18n|notify`, `hooks/`, `typeset.css`) are copied verbatim and the app renders inside the template AppLayout (Profile and Account and security navigation, NavUser with BFF logout, command palette, `SessionGate` over the canonical `auth/AuthBoundary`, 403/500/404 pages, reading-width `contentClassName`). App identity stays in the token layer (PandaAuth steel-blue theme, light-default `index.html`) and the two BFF surfaces: `/me/api/*` (session/antiforgery/logout, `X-XSRF-Token`) in `lib/auth.ts`, and the IDP `/account/mfa/user/*` same-origin client in `lib/mfa-api.ts` (`RequestVerificationToken`). Sensitive MFA operations build their own confirmation dialogs in `security.tsx` with global notify feedback; step-up notices stay inline (the 5-minute window must remain visible). This app **is** the IDP `/me` account-entry contract itself, so `accountEntryUrl` stays empty in its own session.

Template alignment (v0.6.20, `c8e265e10ada01808837ab503f4ce5d070fa5e43`): both registered sync items are applied through the template pipeline — `auth-ui-source.json` (auth-experience, since v0.6.18) and `app-shell-ui-source.json` (app-shell: byte-canonical AppLayout/NavUser/sidebar/DataTable/MetricCard/PageHeader/ErrorBoundary/DataState/CommandPalette plus ContextPanel+guard, including 220px desktop width and 2px menu spacing). AppLayout is byte-canonical: branding goes through the `brand` slot, the localized sidebar group label through the native `navigationLabel` contract, and the template-version footer stays off (opt-in showcase-only). The BFF logout error notice lives in the app-owned `useLogout` (`lib/auth.ts`), so the canonical bare `logout.mutate()` call keeps its failure feedback. Profile and MFA/security flows retain their established page and authorization interactions; they do not contain a suitable separate object-detail workflow.

## Current implementation and limitations

The [backend](src/PandaAuth.Me/Program.cs) contains OIDC challenge/callback, local Cookie, session, antiforgery logout and health entry points. The [Profile page](frontend/src/pages/profile-edit.tsx) manages personal information, and the [Account and security page](frontend/src/pages/security.tsx) lets users self-manage TOTP and recovery codes (same-origin calls to the IDP's `/account/mfa/user/*` with IDP antiforgery tokens; Passkey was retired in AUTH-DELIVERY-002 — sensitive actions now require single-use TOTP+password operation grants). The security page also links to the sign-in email and password change flows. Login history, devices and grants remain planned. The account center opens Profile when profile editing is available and Account and security otherwise.

Default redirect URIs in the local [Auth configuration](src/PandaAuth.Me/appsettings.json) now include the `/me` prefix required by the `/me/callback/login/{provider}` route (local: `http://localhost:9007/me/callback/login/pandaauth`); production values are injected via compose (`Auth__Seed__Me__RedirectUris__*` / `__PostLogoutRedirectUris__*`), and the Server-side Seeder **upserts** existing whitelists to match. The production login flow is verified up to “the IDP renders the login page”, and a scripted OIDC flow verified userinfo, refresh, revocation and logout on 2026-09-17 (the callback carries the `/me` prefix and PKCE `S256`; tampered callback and post-logout refresh-token replay have negative evidence). Real-browser and local-HTTPS acceptance remain outstanding. Cookies always require Secure; logout is not claimed to clear every client session globally.

The [Dockerfile](Dockerfile) uses the **workspace root** as its build context (the project references sibling Share, so it is not a self-contained build from this repository's own context; context filtering comes from the sibling `Dockerfile.dockerignore`, and this repository's `.dockerignore` does not apply to a workspace-root context). The runtime stage starts as the non-root `app` user (uid 1654), carries an image-level `HEALTHCHECK`, and pre-creates plus `chown`s the DataProtection key directory (a missing or root-owned directory makes the application fail closed). That context has produced the me image actually running in production.

For the separate public account center, build the `public-account` target from the same workspace-root context. Its asset base is `/public/me/`, and its health endpoint is `/public/me/healthz`. Deploy it with its own confidential browser client, session API credential and DataProtection volume. The default Docker target continues to serve `/me/`.

## Private profile editor (opt-in)

`/me/profile` edits the authenticated user's name, biography, avatar and independently verified contact email through `/me/api/profile`. Writes use BFF antiforgery and the Server revision; stale versions retain the draft for an explicit reread. Sign-in email, credentials, roles, organization audiences and public profiles have separate owners.

Me `Profile:Enabled` defaults to false. Enabling it exposes the entry and requests delegated `profile.read`/`profile.write` on a fresh sign-in; Server schema, private profile API and explicit Me client registration must be prepared first. Follow the [owning profile contract](https://github.com/PandaLabs2026/panda-auth/blob/main/docs/contracts/self-profile-v1.md) and [Auth #322](https://github.com/PandaLabs2026/panda-auth/issues/322) for t0000/Fleet release and acceptance preparation. Source tests and synthetic browser fixtures do not grant production activation.

## Prerequisites, build and run entry points

Use the .NET SDK selected by [global.json](global.json) (currently 10.0.112 with latestFeature roll-forward). This repository can be built without the private coordination repository, but the public Share repository must be cloned beside it. Commands below run from this repository root.

```bash
git clone https://github.com/PandaLabs2026/panda-auth-me.git
git clone https://github.com/PandaLabs2026/panda-auth-share.git
cd panda-auth-me
```

Share, Node 24 and npm are required. Login validation also requires a working IDP, matching me-web registration and secret, Issuer, callback/logout URLs and local HTTPS. Resolve the blockers first; do not weaken Cookie requirements to make documentation appear one-command ready.

Source build entry points (not proof of a working OIDC login):

```bash
dotnet build PandaAuth.Me.slnx
cd frontend
npm run deps:ci
npm run build
```

Frontend output goes to BFF `wwwroot/me`. The backend entry point is `dotnet run --project src/PandaAuth.Me` from the repository root; current development binding is http://localhost:9007, health path `/me/healthz`. Run `npm run dev` in `frontend` for port 5172; the dev server proxies only the routes the BFF actually owns (`/me/api`, `/me/login`, `/me/callback`, `/me/healthz`) to 9007 and leaves the rest of `/me/*` (including `@vite/client` and source files) to Vite — proxying the whole `/me` prefix breaks HMR, the module graph and source debugging. Full local run instructions await callback/TLS/Issuer validation.

Self-service profile and MFA factor management (TOTP and recovery codes; Passkeys retired 2026-10, legacy rows revocable) are implemented; administrator and cross-client safety boundaries are enforced on the Server side.

## Roadmap and governance

Product roadmap, release gates and community/commercial boundaries remain maintainer-governed until a formal public release. This README documents only the independently reproducible Me build and runtime boundary.

- [Security](SECURITY.md): selected private reporting channel, enablement unverified; no public vulnerability details.
- [Contributing](CONTRIBUTING.md): repository-specific checks and the shared contribution policy.
- [MIT License](LICENSE) for project-owned code/documentation, subject to [license scope](LICENSING.md); third-party terms remain applicable and brand images are excluded.

## Production state keys and bridge proxy

Non-development environments require an existing `Auth:DataProtectionKeyPath` directory.
The service stores separate OpenIddict state credentials in `client-keys.json` in that directory:
version 1, A256KW/A256CBC-HS512 encryption and RSA-2048/RS256 signing. DataProtection still
protects session cookies and antiforgery tokens with application name `PandaAuth.Me`.
The first key file is published atomically without overwriting an existing file; concurrent
creators read the winner. On Unix a newly created file has mode 0600. Mount and back up the
whole private directory, retain its ownership for the container user, and never log its contents.
Corruption or unsupported material stops startup; it does not silently rotate credentials.
Development without a directory retains ephemeral state keys and logs one startup warning.

The first upgrade from ephemeral keys invalidates in-flight login state once; users can restart
login. Later restarts with the same directory preserve state verification and existing session
cookies. Rolling back to an ephemeral-key image again invalidates in-flight state; do not remove
the volume or key file. Atomic initialization is tested, but a multi-instance deployment also
needs a shared DataProtection key ring and filesystem with atomic, no-overwrite rename semantics.
The restart tests use an offline token stub; they do not claim production IDP login acceptance.

The default production bridge stack must set both `PANDA_AUTH_TENANT_NETWORK_MODE=bridge`
and `PANDA_AUTH_TRUSTED_PROXY` to the allocation's exact IPv4 gateway. Same-subnet peers and
loopback cannot supply trusted forwarded headers in bridge mode. Production ports and release
commands are maintained in the sibling meta repository's `deploy/README.md`.

Dependency updates use `npm run deps:install`. Both `deps:ci` and `deps:install` run capacity preflight before invoking pnpm 12.21.0.
