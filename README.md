# InstallConsumer

InstallConsumer is an ASP.NET Core 10 IIS application for managing and remotely running installer tasks on Windows servers.

## Architecture

- IIS hosts the portal through ASP.NET Core Module (in-process), like `TatooOpsPortal`. The portal does not require Node.js.
- The portal uses its own username/password login and secure authentication cookie.
- A new data directory is seeded with the initial administrator `admin` / `123456`. The first login is restricted to the change-password page until the default password is replaced. Passwords are stored as salted PBKDF2 hashes; only administrators can manage users, and every user can change only their own password.
- The portal stores state and uploaded installers under `INSTALLCONSUMER_DATA_DIR` (default: `data` beside the published application).
- The portal's background worker uses Kerberos PowerShell Remoting (WinRM) as the IIS application-pool identity. Silent installers run directly in the remote session. Interactive-wizard installers run through a temporary scheduled task in that same account's logged-in desktop session.
- Only administrators can register targets or upload/delete installers. Authenticated users can submit tasks using those administrator-approved targets and packages.
- Queued task inputs, including passwords, are stored in plaintext in the state file until a worker claims the task. During execution, arguments are kept in a temporary JSON file under the data directory and removed afterward. Restrict access to the data directory. Installer arguments can also be visible to administrators on the target while the process runs.

Installer argument syntax varies by product. For silent mode, configure each EXE's arguments from its vendor documentation. Enter one argument per line and use placeholders such as `{brokerUrl}`, `{username}`, or `{password}`. These arguments are passed directly to the installer without shell expansion. Interactive-wizard mode instead matches known wizard labels and fills the submitted task values; pages without matching fields are left at their defaults.

## Requirements

- Build machine: .NET 10 SDK.
- Portal server: IIS with the .NET 10 Hosting Bundle.
- Target servers: Windows PowerShell Remoting enabled and reachable from the portal server. Interactive-wizard mode also requires the IIS application-pool domain account to be logged into an unlocked desktop session on the target for the entire installation.
- IIS HTTPS binding with a valid certificate.

## Publish and deploy the portal

1. Publish on a machine with the .NET 10 SDK:

   ```powershell
   dotnet publish .\InstallConsumer.csproj -c Release -o .\bin\Release\net10.0\publish
   ```

2. Copy the **contents** of `publish` to `D:\inscom\installconsumer\bin\Release\net10.0\publish`, then set the IIS site's physical path to that exact directory. The root must contain `InstallConsumer.dll` and `web.config`.
3. Install the .NET 10 Hosting Bundle on the server if it is not already installed. An installed .NET 10 Hosting Bundle for `TatooOpsPortal` can host this application too.
4. Create an IIS application pool with **.NET CLR: No Managed Code**, then create a site pointing to the publish directory and bind it to HTTPS. Set the pool's **Start Mode** to `AlwaysRunning`, **Idle Time-out** to `0`, **Maximum Worker Processes** to `1`, and **Disable Overlapped Recycle** to `True`; avoid recycling it during an installation. The included `web.config` configures ASP.NET Core Module and a 513 MiB upload limit. URL Rewrite and ARR are not needed.
5. In IIS Authentication, enable Anonymous Authentication and disable Windows Authentication. The portal's own login protects its management APIs.
6. Put mutable data outside the published application directory. In `web.config`, add an environment variable under the `<aspNetCore>` element, for example:

   ```xml
   <environmentVariables>
     <environmentVariable name="INSTALLCONSUMER_DATA_DIR" value="D:\inscom\installconsumer-data" />
   </environmentVariables>
   ```

   Create that directory and grant Modify permission to the site's app-pool identity. It contains uploaded EXEs, task state, and temporary task payloads.
7. Set the app-pool identity to the domain account used for remote installation, for example `DOMAIN\adm`. Grant that account local administrator and WinRM access on each target. The portal uses the app-pool identity with Kerberos; no password file or per-target credential is stored by the application.
8. Recycle the app pool and open the site's HTTPS URL. Sign in with `admin` / `123456`, then change the default password in **修改密码**. Do not expose a separate application port; IIS hosts the ASP.NET Core process directly.

`MAX_UPLOAD_BYTES` defaults to 512 MiB. The IIS request limit is 513 MiB to allow multipart overhead. If the application upload limit changes, set IIS `maxAllowedContentLength` slightly higher than the file limit.

## Configure remote installation

1. On each target, enable PowerShell Remoting from an elevated PowerShell session if it is not already enabled:

   ```powershell
   Enable-PSRemoting -Force
   ```

2. Keep WinRM reachable only from the portal server's trusted network. Use a domain hostname or FQDN when registering a target; IP addresses are rejected because the connection uses Kerberos.
3. In **配置管理**, add the target hostname. The portal tests a real WinRM command using the IIS app-pool identity and only saves the target if that test succeeds. Use **测试 WinRM 连接** to recheck a saved target.
4. Upload a trusted EXE and choose an execution mode:
   - **静默命令行** runs the vendor-documented arguments directly through WinRM and is the default.
   - **PasuConsumer 向导自动填值** starts a temporary scheduled task in the target's interactive desktop session. The IIS application-pool identity must already be logged in and the desktop must remain unlocked. Known wizard fields (`Location Shortcut`, Broker URL, username/password, database fields, and source queue) are matched by label; other pages are advanced without changing their defaults. The temporary task and files are removed after execution. Before clicking Install, the runner verifies that every supported field was found.
   
   Existing package records default to silent mode. To use interactive mode for an already uploaded EXE, delete it when it has no active tasks, then upload it again with **交互式向导自动填值** selected.
5. In **安装操作**, submit the task values. Interactive mode uses the corresponding values to fill matching wizard fields, clicks **Next** through default-only pages, and clicks **Install** when shown. It reports a clear failure if the interactive task cannot start or the wizard does not expose a recognized page/button.
6. Installers time out after two hours. Exit codes `0`, `1641`, and `3010` are treated as success; `1641`/`3010` indicate a reboot. If IIS stops during a task, the portal marks the task interrupted; check the target before retrying.
7. On the first startup after upgrading from the old agent-based version, existing queued tasks are marked failed and are not run automatically. Review them and submit new tasks after verifying the target configuration.

The application-pool account must have the rights needed by the installer on the target. Interactive-wizard mode runs under that account's existing desktop logon; it does not store a second password or log on a user. The wizard is visible in that desktop session, and interactive automation temporarily uses its clipboard. The IIS data directory and task history may contain sensitive installer parameters; restrict access and do not store the account password in a plaintext file.

## Development and checks

- Run the portal locally with `dotnet run --project .\InstallConsumer.csproj`; sign in with the seeded administrator account on a fresh data directory. Local development uses the current Windows identity for Kerberos, so remote tests require a domain account with target permissions.
