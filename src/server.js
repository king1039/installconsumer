const crypto = require("node:crypto");
const fs = require("node:fs/promises");
const path = require("node:path");
const express = require("express");
const multer = require("multer");

const app = express();
const port = Number(process.env.PORT || 3000);
const dataDirectory = path.resolve(process.env.DATA_DIR || path.join(__dirname, "..", "data"));
const uploadDirectory = path.join(dataDirectory, "uploads");
const statePath = path.join(dataDirectory, "state.json");
const adminToken = process.env.ADMIN_TOKEN || "";
const maxUploadBytes = Number(process.env.MAX_UPLOAD_BYTES || 536870912);
const fields = [
  "installName",
  "brokerUrl",
  "username",
  "password",
  "datasource",
  "databaseName",
  "databaseSchema",
  "sourceQueue",
];
const allowedPlaceholders = new Set(fields.map((field) => `{${field}}`));

if (adminToken.length < 24) {
  throw new Error("Set ADMIN_TOKEN to a random secret of at least 24 characters.");
}
if (!Number.isSafeInteger(maxUploadBytes) || maxUploadBytes < 1) {
  throw new Error("MAX_UPLOAD_BYTES must be a positive integer.");
}

app.disable("x-powered-by");
app.use(express.json({ limit: "1mb" }));
app.use(express.static(path.join(__dirname, "..", "public")));

const storage = multer.diskStorage({
  destination: (_req, _file, callback) => callback(null, uploadDirectory),
  filename: (_req, _file, callback) => callback(null, `${crypto.randomUUID()}.upload`),
});
const receiveUpload = multer({
  storage,
  limits: { fileSize: maxUploadBytes, files: 1 },
});

let writeQueue = Promise.resolve();

async function ensureStorage() {
  await fs.mkdir(uploadDirectory, { recursive: true });
  try {
    await fs.access(statePath);
  } catch {
    await fs.writeFile(statePath, JSON.stringify({ servers: [], apps: [], tasks: [] }, null, 2));
  }
}

async function readStateUnlocked() {
  const contents = await fs.readFile(statePath, "utf8");
  return JSON.parse(contents);
}

async function readState() {
  await writeQueue;
  return readStateUnlocked();
}

async function writeStateUnlocked(state) {
  const temporaryPath = `${statePath}.${crypto.randomUUID()}.tmp`;
  await fs.writeFile(temporaryPath, JSON.stringify(state, null, 2), { mode: 0o600 });
  await fs.rename(temporaryPath, statePath);
}

function mutateState(mutator) {
  const operation = writeQueue.then(async () => {
    const state = await readStateUnlocked();
    const result = await mutator(state);
    await writeStateUnlocked(state);
    return result;
  });
  writeQueue = operation.catch(() => {});
  return operation;
}

function safeEqual(left, right) {
  const a = Buffer.from(left);
  const b = Buffer.from(right);
  return a.length === b.length && crypto.timingSafeEqual(a, b);
}

function requireAdmin(req, res, next) {
  const token = req.get("x-admin-token") || "";
  if (!safeEqual(token, adminToken)) {
    return res.status(401).json({ error: "需要有效的管理员令牌。" });
  }
  next();
}

function tokenHash(token) {
  return crypto.createHash("sha256").update(token).digest("hex");
}

async function authenticateAgent(req, res, next) {
  const serverId = req.get("x-agent-id") || "";
  const token = (req.get("authorization") || "").replace(/^Bearer\s+/i, "");
  const state = await readState();
  const server = state.servers.find((item) => item.id === serverId);
  if (!server || !safeEqual(tokenHash(token), server.tokenHash)) {
    return res.status(401).json({ error: "代理身份验证失败。" });
  }
  req.agentServer = server;
  next();
}

function validText(value, maxLength = 512) {
  return typeof value === "string" && value.length <= maxLength;
}

function activeFor(state, predicate) {
  return state.tasks.some(
    (task) => predicate(task) && (task.status === "queued" || task.status === "running"),
  );
}

function publicServer(server) {
  const { tokenHash: _tokenHash, ...safeServer } = server;
  return safeServer;
}

app.get("/api/status", requireAdmin, async (_req, res) => {
  res.json({ ok: true });
});

app.get("/api/servers", requireAdmin, async (_req, res) => {
  const state = await readState();
  res.json(state.servers.map(publicServer));
});

app.post("/api/servers", requireAdmin, async (req, res) => {
  const name = typeof req.body.name === "string" ? req.body.name.trim() : "";
  if (!name || name.length > 100) {
    return res.status(400).json({ error: "Server 名称必填，且不能超过 100 个字符。" });
  }
  const result = await mutateState((state) => {
    if (state.servers.some((server) => server.name.toLowerCase() === name.toLowerCase())) {
      return { error: "该 Server 名称已存在。" };
    }
    const token = crypto.randomBytes(32).toString("base64url");
    const server = {
      id: crypto.randomUUID(),
      name,
      tokenHash: tokenHash(token),
      createdAt: new Date().toISOString(),
      lastSeenAt: null,
    };
    state.servers.push(server);
    return { server: publicServer(server), agentToken: token };
  });
  if (result.error) return res.status(409).json({ error: result.error });
  res.status(201).json(result);
});

app.delete("/api/servers/:id", requireAdmin, async (req, res) => {
  const result = await mutateState((state) => {
    const server = state.servers.find((item) => item.id === req.params.id);
    if (!server) return { status: 404, error: "找不到该 Server。" };
    if (activeFor(state, (task) => task.serverId === server.id)) {
      return { status: 409, error: "该 Server 仍有排队或执行中的任务，暂时不能删除。" };
    }
    state.servers = state.servers.filter((item) => item.id !== server.id);
    return {};
  });
  if (result.error) return res.status(result.status).json({ error: result.error });
  res.status(204).end();
});

app.get("/api/apps", requireAdmin, async (_req, res) => {
  const state = await readState();
  res.json(
    state.apps.map(({ id, name, argsTemplate, createdAt }) => ({
      id,
      name,
      argsTemplate,
      createdAt,
    })),
  );
});

app.post("/api/apps", requireAdmin, receiveUpload.single("exe"), async (req, res) => {
  if (!req.file) return res.status(400).json({ error: "请选择 EXE 文件。" });
  const originalName = path.basename(req.file.originalname || "");
  if (path.extname(originalName).toLowerCase() !== ".exe") {
    await fs.rm(req.file.path, { force: true });
    return res.status(400).json({ error: "只允许上传 .exe 文件。" });
  }

  const argsTemplate = (req.body.argsTemplate || "")
    .split(/\r?\n/)
    .map((argument) => argument.trim())
    .filter(Boolean);
  if (argsTemplate.length > 100 || argsTemplate.some((arg) => arg.length > 2048)) {
    await fs.rm(req.file.path, { force: true });
    return res.status(400).json({ error: "参数模板最多 100 行，每行不能超过 2048 个字符。" });
  }
  const placeholders = argsTemplate.join("\n").match(/\{[^{}]+\}/g) || [];
  if (placeholders.some((placeholder) => !allowedPlaceholders.has(placeholder))) {
    await fs.rm(req.file.path, { force: true });
    return res.status(400).json({ error: "参数模板包含不支持的占位符。" });
  }

  const record = {
    id: crypto.randomUUID(),
    name: originalName,
    storedName: path.basename(req.file.path),
    argsTemplate,
    createdAt: new Date().toISOString(),
  };
  try {
    await mutateState((state) => {
      state.apps.push(record);
    });
  } catch (error) {
    await fs.rm(req.file.path, { force: true });
    throw error;
  }
  res.status(201).json({
    id: record.id,
    name: record.name,
    argsTemplate: record.argsTemplate,
    createdAt: record.createdAt,
  });
});

app.delete("/api/apps/:id", requireAdmin, async (req, res) => {
  const result = await mutateState((state) => {
    const record = state.apps.find((item) => item.id === req.params.id);
    if (!record) return { status: 404, error: "找不到该 EXE 文件。" };
    if (activeFor(state, (task) => task.appId === record.id)) {
      return { status: 409, error: "该 EXE 仍有关联的排队或执行中任务，暂时不能删除。" };
    }
    state.apps = state.apps.filter((item) => item.id !== record.id);
    return { storedName: record.storedName };
  });
  if (result.error) return res.status(result.status).json({ error: result.error });
  await fs.rm(path.join(uploadDirectory, result.storedName), { force: true });
  res.status(204).end();
});

app.get("/api/tasks", requireAdmin, async (_req, res) => {
  const state = await readState();
  res.json(
    state.tasks
      .slice()
      .sort((a, b) => b.createdAt.localeCompare(a.createdAt))
      .slice(0, 50)
      .map((task) => ({
        id: task.id,
        serverName: state.servers.find((server) => server.id === task.serverId)?.name || "已删除的 Server",
        appName: task.appName,
        status: task.status,
        createdAt: task.createdAt,
        finishedAt: task.finishedAt || null,
        exitCode: task.exitCode ?? null,
        error: task.error || null,
      })),
  );
});

app.post("/api/install-tasks", requireAdmin, async (req, res) => {
  const values = {};
  for (const field of fields) {
    const value = req.body[field] ?? "";
    if (!validText(value, field === "password" ? 2048 : 512)) {
      return res.status(400).json({ error: `字段 ${field} 的内容无效或过长。` });
    }
    values[field] = value;
  }
  if (!values.installName.trim()) {
    return res.status(400).json({ error: "请输入安装后的名称。" });
  }
  const result = await mutateState((state) => {
    const server = state.servers.find((item) => item.id === req.body.serverId);
    const installer = state.apps.find((item) => item.id === req.body.appId);
    if (!server) return { error: "请选择有效的 Server。" };
    if (!installer) return { error: "请选择有效的 EXE 文件。" };
    const task = {
      id: crypto.randomUUID(),
      serverId: server.id,
      appId: installer.id,
      appName: installer.name,
      status: "queued",
      createdAt: new Date().toISOString(),
      values,
    };
    state.tasks.push(task);
    return { id: task.id, status: task.status };
  });
  if (result.error) return res.status(400).json({ error: result.error });
  res.status(202).json(result);
});

app.get("/api/agent/tasks/next", authenticateAgent, async (req, res) => {
  const result = await mutateState((state) => {
    const server = state.servers.find((item) => item.id === req.agentServer.id);
    if (!server) return { status: 401 };
    server.lastSeenAt = new Date().toISOString();
    const task = state.tasks.find(
      (item) => item.serverId === server.id && item.status === "queued",
    );
    if (!task) return { status: 204 };
    const installer = state.apps.find((item) => item.id === task.appId);
    if (!installer) {
      task.status = "failed";
      task.error = "安装包已不存在。";
      task.finishedAt = new Date().toISOString();
      delete task.values;
      return { status: 204 };
    }
    const values = task.values;
    task.status = "running";
    task.startedAt = new Date().toISOString();
    delete task.values;
    return {
      task: {
        id: task.id,
        appName: installer.name,
        argsTemplate: installer.argsTemplate,
        values,
        packageUrl: `/api/agent/tasks/${task.id}/package`,
      },
    };
  });
  if (result.status === 204) return res.status(204).end();
  if (result.status === 401) return res.status(401).json({ error: "代理已被注销。" });
  if (result.error) return res.status(result.status).json({ error: result.error });
  res.json(result.task);
});

app.post("/api/agent/heartbeat", authenticateAgent, async (req, res) => {
  const result = await mutateState((state) => {
    const server = state.servers.find((item) => item.id === req.agentServer.id);
    if (!server) return false;
    server.lastSeenAt = new Date().toISOString();
    return true;
  });
  if (!result) return res.status(401).json({ error: "代理已被注销。" });
  res.status(204).end();
});

app.get("/api/agent/tasks/:id/package", authenticateAgent, async (req, res) => {
  const state = await readState();
  const task = state.tasks.find(
    (item) =>
      item.id === req.params.id &&
      item.serverId === req.agentServer.id &&
      item.status === "running",
  );
  const installer = task && state.apps.find((item) => item.id === task.appId);
  if (!installer) return res.status(404).json({ error: "找不到此任务的安装包。" });
  res.download(path.join(uploadDirectory, installer.storedName), installer.name);
});

app.post("/api/agent/tasks/:id/result", authenticateAgent, async (req, res) => {
  if (!["success", "failed"].includes(req.body.status)) {
    return res.status(400).json({ error: "任务状态无效。" });
  }
  const result = await mutateState((state) => {
    const task = state.tasks.find(
      (item) =>
        item.id === req.params.id &&
        item.serverId === req.agentServer.id &&
        item.status === "running",
    );
    if (!task) return { error: "找不到正在执行的任务。" };
    task.status = req.body.status;
    task.finishedAt = new Date().toISOString();
    if (Number.isInteger(req.body.exitCode)) task.exitCode = req.body.exitCode;
    if (req.body.error && validText(req.body.error, 500)) task.error = req.body.error;
    delete task.values;
    return {};
  });
  if (result.error) return res.status(404).json({ error: result.error });
  res.status(204).end();
});

app.use((error, _req, res, _next) => {
  if (error instanceof multer.MulterError && error.code === "LIMIT_FILE_SIZE") {
    return res.status(413).json({ error: "文件超过上传大小限制。" });
  }
  console.error("Request failed:", error.message);
  res.status(500).json({ error: "服务器处理请求失败。" });
});

async function start() {
  await ensureStorage();
  return new Promise((resolve, reject) => {
    const server = app.listen(port, "127.0.0.1", () => {
      const address = server.address();
      console.log(`Installer portal listening on http://127.0.0.1:${address.port}`);
      resolve(server);
    });
    server.once("error", reject);
  });
}

if (require.main === module) {
  start().catch((error) => {
    console.error("Unable to start installer portal:", error);
    process.exitCode = 1;
  });
}

module.exports = { app, start };
