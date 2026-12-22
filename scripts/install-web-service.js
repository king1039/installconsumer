const path = require("node:path");
const Service = require("node-windows").Service;
const configureServiceAccount = require("./configure-service-account");

const service = new Service({
  name: "InstallConsumerPortal",
  description: "InstallConsumer web portal API for IIS reverse proxy.",
  script: path.join(__dirname, "..", "src", "server.js"),
  workingDirectory: path.join(__dirname, ".."),
});

configureServiceAccount(service, "WEB_SERVICE");
service.on("install", () => service.start());
service.on("alreadyinstalled", () => {
  console.error("InstallConsumerPortal is already installed.");
  process.exitCode = 1;
});
service.on("error", (error) => {
  console.error("Windows service installation failed:", error.message);
  process.exitCode = 1;
});
service.install();
