# InstallConsumer

InstallConsumer is an ASP.NET Core 10 IIS application for managing installer tasks, plus a Node.js Windows service agent that runs on each target server.

## Architecture

- IIS hosts the portal through ASP.NET Core Module (in-process), like `TatooOpsPortal`. The portal does not require Node.js.
- The portal uses its own username/password login and secure authentication cookie. `/api/agent` remains anonymous at IIS and authenticates each agent with its server-specific bearer token.
- A new data directory is seeded with the initial administrator `admin` / `123456`. Change this password after the first login. Passwords are stored as salted PBKDF2 hashes; only administrators can manage users, and every user can change only their own password.
- The portal stores state and uploaded installers under `INSTALLCONSUMER_DATA_DIR` (default: `data` beside the published application).
- Target servers run the Node.js agent service. It polls the portal, downloads tasks assigned to its server ID, and starts the chosen installer directly without a command shell.
- Queued task inputs, including passwords, are stored in plaintext until an agent claims the task. Restrict access to the data directory; task inputs are removed when claimed.

Installer argument syntax varies by product. Configure each EXE's arguments from its vendor documentation. Enter one argument per line and use placeholders such as `{brokerUrl}`, `{username}`, or `{password}`. These arguments are passed directly to the installer without shell expansion.

## Requirements

- Build machine: .NET 10 SDK.
- Portal server: IIS with the .NET 10 Hosting Bundle.
- Target servers: Node.js 20 or later.
- IIS HTTPS binding with a valid certificate. Agent endpoints must use HTTPS except for localhost development.

## Publish and deploy the portal

1. Publish on a machine with the .NET 10 SDK:

   ```powershell
   dotnet publish .\InstallConsumer.csproj -c Release -o .\bin\Release\net10.0\publish
   ```

2. Copy the **contents** of `publish` to `D:\inscom\installconsumer\bin\Release\net10.0\publish`, then set the IIS site's physical path to that exact directory. The root must contain `InstallConsumer.dll` and `web.config`.
3. Install the .NET 10 Hosting Bundle on the server if it is not already installed. An installed .NET 10 Hosting Bundle for `TatooOpsPortal` can host this application too.
4. Create an IIS application pool with **.NET CLR: No Managed Code**, then create a site pointing to the publish directory and bind it to HTTPS. The included `web.config` configures ASP.NET Core Module, allows the application login page, and sets a 513 MiB upload limit. URL Rewrite and ARR are not needed.
5. In IIS Authentication, enable Anonymous Authentication and disable Windows Authentication. The app login protects management APIs; `/api/agent` is separately authenticated by its bearer token.
6. Put mutable data outside the published application directory. In `web.config`, add an environment variable under the `<aspNetCore>` element, for example:

   ```xml
   <environmentVariables>
     <environmentVariable name="INSTALLCONSUMER_DATA_DIR" value="D:\inscom\installconsumer-data" />
   </environmentVariables>
   ```

   Create that directory and grant Modify permission to the site's app-pool identity (for example, `IIS AppPool\InstallConsumer`). It contains uploaded EXEs and queued task inputs.
7. Recycle the app pool and open the site's HTTPS URL. Sign in with `admin` / `123456`, then change the default password in **修改密码**. Do not expose a separate application port; IIS hosts the ASP.NET Core process directly.

`MAX_UPLOAD_BYTES` defaults to 512 MiB. The IIS request limit is 513 MiB to allow multipart overhead. If the application upload limit changes, set IIS `maxAllowedContentLength` slightly higher than the file limit.

## Install a target-server agent

1. In **配置管理**, add a unique server and download its one-time `agent-config.json`.
2. Copy the published directory to the target server, place `agent-config.json` in its root, and run `npm ci` in that directory. The portal server itself does not need Node.js.
3. Protect `agent-config.json` so only the agent service account and administrators can read it. If stored elsewhere, set `INSTALL_AGENT_CONFIG` in the agent service installation shell.
4. Optionally set `AGENT_SERVICE_ACCOUNT`, `AGENT_SERVICE_PASSWORD`, and `AGENT_SERVICE_DOMAIN` before installing the service. From an elevated terminal, run:

   ```powershell
   npm run install:agent-service
   ```

   If no service identity is configured, the agent runs as Local System. Grant it only the local rights required by the intended installers.

The portal marks a server online when its agent has polled within the last 20 seconds. Deleting a server invalidates its token; reinstall/re-register an agent to restore connectivity.

## Development and checks

- Run the portal locally with `dotnet run --project .\InstallConsumer.csproj`; sign in with the seeded administrator account on a fresh data directory.
- Run agent tests with `npm test`.
