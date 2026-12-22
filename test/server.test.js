const assert = require("node:assert/strict");
const crypto = require("node:crypto");
const fs = require("node:fs/promises");
const os = require("node:os");
const path = require("node:path");
const { after, before, test } = require("node:test");

const temporaryDirectory = require("node:fs").mkdtempSync(path.join(os.tmpdir(), "installconsumer-test-"));
const adminToken = "test-admin-token-" + crypto.randomBytes(24).toString("hex");
process.env.ADMIN_TOKEN = adminToken;
process.env.DATA_DIR = temporaryDirectory;
process.env.PORT = "0";

const { start } = require("../src/server");
let httpServer;
let baseUrl;

before(async () => {
  httpServer = await start();
  baseUrl = `http://127.0.0.1:${httpServer.address().port}`;
});

after(async () => {
  if (httpServer?.listening) {
    await new Promise((resolve, reject) => httpServer.close((error) => error ? reject(error) : resolve()));
  }
  await fs.rm(temporaryDirectory, { recursive: true, force: true });
});

function adminHeaders(extra = {}) {
  return { "x-admin-token": adminToken, ...extra };
}

test("administer servers, upload an installer, and dispatch a task", async () => {
  const [serverResponse, secondServerResponse] = await Promise.all([
    fetch(`${baseUrl}/api/servers`, {
      method: "POST",
      headers: adminHeaders({ "content-type": "application/json" }),
      body: JSON.stringify({ name: "target-01" }),
    }),
    fetch(`${baseUrl}/api/servers`, {
      method: "POST",
      headers: adminHeaders({ "content-type": "application/json" }),
      body: JSON.stringify({ name: "target-02" }),
    }),
  ]);
  assert.equal(serverResponse.status, 201);
  assert.equal(secondServerResponse.status, 201);
  const { server, agentToken } = await serverResponse.json();
  const listedServers = await fetch(`${baseUrl}/api/servers`, { headers: adminHeaders() }).then((response) => response.json());
  assert.equal(listedServers.length, 2);
  assert.equal("tokenHash" in listedServers[0], false);
  assert.equal((await fetch(`${baseUrl}/api/servers`, {
    method: "POST",
    headers: adminHeaders({ "content-type": "application/json" }),
    body: JSON.stringify({ name: "TARGET-01" }),
  })).status, 409);

  const form = new FormData();
  form.append("exe", new Blob([Buffer.from("fake exe bytes")]), "worker-4.12.0.exe");
  form.append("argsTemplate", "--name\n{installName}\n--password\n{password}");
  const uploadResponse = await fetch(`${baseUrl}/api/apps`, {
    method: "POST",
    headers: adminHeaders(),
    body: form,
  });
  assert.equal(uploadResponse.status, 201);
  const installer = await uploadResponse.json();
  assert.equal(installer.name, "worker-4.12.0.exe");

  const password = "do-not-store-in-plaintext-9283";
  const taskResponse = await fetch(`${baseUrl}/api/install-tasks`, {
    method: "POST",
    headers: adminHeaders({ "content-type": "application/json" }),
    body: JSON.stringify({
      serverId: server.id,
      appId: installer.id,
      installName: "Orders",
      password,
    }),
  });
  assert.equal(taskResponse.status, 202);
  const task = await taskResponse.json();
  const storedState = await fs.readFile(path.join(temporaryDirectory, "state.json"), "utf8");
  assert.equal(storedState.includes(password), true);
  assert.equal(storedState.includes(agentToken), false);

  const agentHeaders = { "x-agent-id": server.id, authorization: `Bearer ${agentToken}` };
  const claimedResponse = await fetch(`${baseUrl}/api/agent/tasks/next`, { headers: agentHeaders });
  assert.equal(claimedResponse.status, 200);
  const claimedTask = await claimedResponse.json();
  assert.equal(claimedTask.id, task.id);
  assert.equal(claimedTask.values.password, password);
  const claimedState = await fs.readFile(path.join(temporaryDirectory, "state.json"), "utf8");
  assert.equal(claimedState.includes(password), false);
  const packageResponse = await fetch(new URL(claimedTask.packageUrl, baseUrl), { headers: agentHeaders });
  assert.equal(packageResponse.status, 200);
  assert.equal(Buffer.from(await packageResponse.arrayBuffer()).toString(), "fake exe bytes");
  assert.equal((await fetch(`${baseUrl}/api/agent/heartbeat`, {
    method: "POST",
    headers: agentHeaders,
  })).status, 204);
  const activeServer = await fetch(`${baseUrl}/api/servers`, { headers: adminHeaders() }).then((response) => response.json());
  assert.ok(activeServer.find((item) => item.id === server.id).lastSeenAt);

  const blockedDelete = await fetch(`${baseUrl}/api/apps/${installer.id}`, {
    method: "DELETE",
    headers: adminHeaders(),
  });
  assert.equal(blockedDelete.status, 409);

  const resultResponse = await fetch(`${baseUrl}/api/agent/tasks/${task.id}/result`, {
    method: "POST",
    headers: { ...agentHeaders, "content-type": "application/json" },
    body: JSON.stringify({ status: "success", exitCode: 0 }),
  });
  assert.equal(resultResponse.status, 204);
  const completedState = await fs.readFile(path.join(temporaryDirectory, "state.json"), "utf8");
  assert.equal(completedState.includes(password), false);

  assert.equal((await fetch(`${baseUrl}/api/apps/${installer.id}`, { method: "DELETE", headers: adminHeaders() })).status, 204);
  assert.equal((await fetch(`${baseUrl}/api/servers/${server.id}`, { method: "DELETE", headers: adminHeaders() })).status, 204);
  assert.equal((await fetch(`${baseUrl}/api/agent/tasks/next`, { headers: { "x-agent-id": server.id, authorization: "Bearer invalid" } })).status, 401);
});
