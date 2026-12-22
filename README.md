# InstallConsumer

IIS-hosted Chinese-language portal for managing target Windows servers, uploading EXE installers, configuring vendor-specific silent-install argument templates, and dispatching installation tasks to Windows agents.

## Architecture

- IIS terminates HTTPS and reverse-proxies requests to the Node.js portal at `127.0.0.1:3000`.
- The portal stores uploaded installers and task state under `DATA_DIR`.
- Each target server runs an authenticated Windows service. It polls the portal, downloads tasks assigned to its server ID, and starts the chosen installer directly (no command shell).
- IIS Windows Authentication protects the portal and management API. The proxy forwards the authenticated Windows account in `X-Authenticated-User`; agent routes use their per-server bearer token instead.
- Queued task inputs, including passwords, are stored as plaintext in portal state until an agent claims the task. They are removed from the task record when claimed. Restrict access to `DATA_DIR`; completed task records do not retain inputs.

Installer argument syntax varies by product. The administrator must configure each EXE's arguments from its vendor documentation. Enter one argument per line and use placeholders such as `{brokerUrl}`, `{username}`, or `{password}`. These argument strings are passed directly to the installer without shell expansion. Installers may expose command-line arguments (including passwords) in process listings to local administrators; use only trusted installers and follow the vendor's credential-handling guidance.

## Requirements

- Windows Server with IIS, IIS URL Rewrite, and Application Request Routing (ARR); enable ARR proxying in IIS Manager.
- Node.js 20 or later on the portal host and each target server.
- IIS HTTPS binding with a valid certificate. Agent endpoints must use HTTPS except for localhost development.

## Configure the portal

1. Install Node dependencies: `npm ci`.
2. Optionally set machine environment variables `PORT` (default `3000`), `DATA_DIR` (default `.\data`), and `MAX_UPLOAD_BYTES` (default 512 MiB). If you change the upload limit, update the IIS request-filtering limit in `web.config` to match.
3. Optionally configure a dedicated Windows service identity by setting `WEB_SERVICE_ACCOUNT`, `WEB_SERVICE_PASSWORD`, and optionally `WEB_SERVICE_DOMAIN` in the installation shell. If unset, the portal service runs as Local System. Start the portal service from an elevated terminal: `npm run install:web-service`.
4. Install IIS Windows Authentication and URL Authorization features. At the IIS server level, open URL Rewrite **View Server Variables** and allow `HTTP_X_AUTHENTICATED_USER`.
5. Create an IIS site pointing to this folder, install URL Rewrite and ARR, enable ARR proxying, and bind the site to HTTPS. The included `web.config` proxies the site to the local Node service, enables Windows Authentication for the portal, and leaves `/api/agent` anonymous for agent-token authentication.
6. In IIS Authentication, enable Windows Authentication and disable Anonymous Authentication for the site. In Authorization Rules, allow only the Windows/domain group that should manage installations. Keep `/api/agent` available to anonymous requests; the agent API validates its per-server bearer token.
7. Grant the portal service account modify access to `DATA_DIR`. Protect this directory: it contains uploaded EXEs and queued task inputs in plaintext.

Do not expose the portal directly on the network through port 3000. Keep it loopback-only behind IIS, require HTTPS, and restrict IIS authorization to the intended Windows/domain group.

## Add a target server

1. In **配置管理**, add a unique server name and immediately download its one-time `agent-config.json`.
2. Copy the application folder and that configuration file to the target Windows Server, then run `npm ci` in the folder. Protect the config file with an ACL that allows only the agent service account and administrators to read it.
3. Configure `INSTALL_AGENT_CONFIG` to the protected file path if it is not in the application folder. Optionally set `AGENT_SERVICE_ACCOUNT`, `AGENT_SERVICE_PASSWORD`, and `AGENT_SERVICE_DOMAIN` in the installation shell to run under a dedicated service identity; if unset, the agent runs as Local System. Run `npm run install:agent-service` from an elevated terminal.
4. Grant the agent service account the minimum required local rights to install the intended software. Keep outbound HTTPS access to the portal and avoid granting broad domain privileges. Prefer a dedicated identity over Local System when compatible with the installers.

The portal marks a server online when its agent has polled within the last 20 seconds. Deleting a server invalidates its token; reinstall/re-register an agent to restore connectivity.

## Upload an installer and run a task

1. Upload a trusted `.exe` and enter its vendor-documented silent-install arguments, one argument per line. Each line is one complete argument; do not add quote characters just to group spaces. Placeholders are substituted as literal argument text; they are not evaluated as shell commands.
2. Select a server and the full versioned EXE name on **安装操作**, fill in the installation fields, and submit. The task is stored in `DATA_DIR\state.json` while queued and delivered only to the selected server's authenticated agent. Task inputs are removed from the record when the agent claims it.
3. A zero exit code is reported as success. The portal records status, timestamps, and exit code, but does not store installer output or completed task inputs.

The portal cannot infer installer flags, detect product-specific success conditions, or guarantee that an installer supports unattended operation. Validate a template against the vendor's instructions before using it on a production server.

## Development and checks

- `npm start` starts the portal on `http://127.0.0.1:3000`; configure `DATA_DIR` first if needed. Management API requests require the `X-Authenticated-User` header normally supplied by IIS.
- `npm test` runs the focused agent argument/configuration tests.
