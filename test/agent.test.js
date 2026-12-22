const test = require("node:test");
const assert = require("node:assert/strict");
const { renderArgument, validateConfig } = require("../src/agent");

test("renders supported placeholders without shell interpretation", () => {
  assert.equal(
    renderArgument("--database={databaseName}", { databaseName: "Orders & Billing" }),
    "--database=Orders & Billing",
  );
});

test("rejects unknown argument placeholders", () => {
  assert.throws(() => renderArgument("{arbitraryCommand}", {}), /Unsupported argument placeholder/);
});

test("requires HTTPS for non-local agent API endpoints", () => {
  assert.throws(
    () => validateConfig({ serverId: "server-1", token: "x".repeat(32), apiBase: "http://example.test" }),
    /must use HTTPS/,
  );
});
