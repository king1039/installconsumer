const crypto = require("node:crypto");
const fs = require("node:fs/promises");
const os = require("node:os");
const path = require("node:path");
const { spawn } = require("node:child_process");
const { createWriteStream } = require("node:fs");
const { Readable } = require("node:stream");
const { pipeline } = require("node:stream/promises");

const configPath = path.resolve(process.env.INSTALL_AGENT_CONFIG || path.join(__dirname, "..", "agent-config.json"));
const allowedFields = new Set([
  "installName",
  "brokerUrl",
  "username",
  "password",
  "datasource",
  "databaseName",
  "databaseSchema",
  "sourceQueue",
]);

function validateConfig(config) {
  if (!config || typeof config !== "object" || typeof config.serverId !== "string" || !config.serverId) {
    throw new Error("Agent config must contain serverId.");
  }
  if (typeof config.token !== "string" || config.token.length < 32) {
    throw new Error("Agent config must contain a valid token.");
  }
  const apiUrl = new URL(config.apiBase);
  if (apiUrl.protocol !== "https:" && !["localhost", "127.0.0.1"].includes(apiUrl.hostname)) {
    throw new Error("Agent API must use HTTPS except for localhost development.");
  }
  return apiUrl.origin.replace(/\/+$/, "");
}

function renderArgument(template, values) {
  return template.replace(/\{([^{}]+)\}/g, (_match, field) => {
    if (!allowedFields.has(field)) throw new Error(`Unsupported argument placeholder: ${field}`);
    return values[field] || "";
  });
}

async function requestJson(apiBase, endpoint, token, serverId, options = {}) {
  const response = await fetch(new URL(endpoint, apiBase), {
    ...options,
    headers: {
      authorization: `Bearer ${token}`,
      "x-agent-id": serverId,
      ...(options.headers || {}),
    },
  });
  return response;
}

async function downloadPackage(apiBase, task, token, serverId) {
  const response = await requestJson(apiBase, task.packageUrl, token, serverId);
  if (!response.ok) throw new Error(`Package download failed with HTTP ${response.status}.`);
  const filePath = path.join(os.tmpdir(), `installconsumer-${crypto.randomUUID()}.exe`);
  try {
    await pipeline(Readable.fromWeb(response.body), createWriteStream(filePath, { mode: 0o600 }));
  } catch (error) {
    await fs.rm(filePath, { force: true });
    throw error;
  }
  return filePath;
}

function runInstaller(executable, args) {
  return new Promise((resolve, reject) => {
    const child = spawn(executable, args, {
      cwd: path.dirname(executable),
      windowsHide: true,
      shell: false,
      stdio: "ignore",
    });
    child.once("error", reject);
    child.once("close", (code) => resolve(code));
  });
}

async function report(apiBase, taskId, token, serverId, status, exitCode, error) {
  const response = await requestJson(
    apiBase,
    `/api/agent/tasks/${encodeURIComponent(taskId)}/result`,
    token,
    serverId,
    {
      method: "POST",
      headers: { "content-type": "application/json" },
      body: JSON.stringify({ status, exitCode, error }),
    },
  );
  if (!response.ok) throw new Error(`Task result upload failed with HTTP ${response.status}.`);
}

async function executeTask(apiBase, task, token, serverId) {
  let executable;
  let status = "failed";
  let exitCode;
  let error;
  const heartbeat = setInterval(async () => {
    try {
      const response = await requestJson(apiBase, "/api/agent/heartbeat", token, serverId, { method: "POST" });
      if (!response.ok) console.error(`Agent heartbeat failed with HTTP ${response.status}.`);
    } catch (heartbeatError) {
      console.error("Agent heartbeat failed:", heartbeatError.message);
    }
  }, 5000);
  try {
    const args = task.argsTemplate.map((argument) => renderArgument(argument, task.values));
    executable = await downloadPackage(apiBase, task, token, serverId);
    exitCode = await runInstaller(executable, args);
    if (exitCode === 0) {
      status = "success";
    } else {
      error = `Installer exited with code ${exitCode}.`;
    }
  } catch (taskError) {
    error = taskError.message.slice(0, 500);
  } finally {
    clearInterval(heartbeat);
    if (executable) {
      try {
        await fs.rm(executable, { force: true });
      } catch (cleanupError) {
        error = `Unable to remove temporary installer: ${cleanupError.message}`.slice(0, 500);
        status = "failed";
      }
    }
  }
  await report(apiBase, task.id, token, serverId, status, exitCode, error);
}

async function runAgent() {
  const config = JSON.parse(await fs.readFile(configPath, "utf8"));
  const apiBase = validateConfig(config);
  console.log(`Installer agent started for server ${config.serverId}.`);
  while (true) {
    try {
      const response = await requestJson(apiBase, "/api/agent/tasks/next", config.token, config.serverId);
      if (response.status === 204) {
        await new Promise((resolve) => setTimeout(resolve, 3000));
        continue;
      }
      if (!response.ok) throw new Error(`Task poll failed with HTTP ${response.status}.`);
      await executeTask(apiBase, await response.json(), config.token, config.serverId);
    } catch (error) {
      console.error("Agent request failed:", error.message);
      await new Promise((resolve) => setTimeout(resolve, 5000));
    }
  }
}

if (require.main === module) {
  runAgent().catch((error) => {
    console.error("Unable to start installer agent:", error);
    process.exitCode = 1;
  });
}

module.exports = { renderArgument, validateConfig };
