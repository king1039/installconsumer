const path = require("node:path");
const Service = require("node-windows").Service;
const configureServiceAccount = require("./configure-service-account");

const service = new Service({
  name: "InstallConsumerAgent",
  description: "Polls the InstallConsumer portal for authorized installer tasks.",
  script: path.join(__dirname, "..", "src", "agent.js"),
  workingDirectory: path.join(__dirname, ".."),
  env: [
    { name: "INSTALL_AGENT_CONFIG", value: path.join(__dirname, "..", "agent-config.json") },
  ],
});

configureServiceAccount(service, "AGENT_SERVICE");
service.on("install", () => service.start());
service.on("alreadyinstalled", () => {
  console.error("InstallConsumerAgent is already installed.");
  process.exitCode = 1;
});
service.on("error", (error) => {
  console.error("Windows service installation failed:", error.message);
  process.exitCode = 1;
});
service.install();
