(() => {
  const defaultNewUserPassword = "12345678";
  const fields = ["installName", "brokerUrl", "username", "password", "datasource", "databaseName", "databaseSchema", "sourceQueue"];
  const state = { servers: [], apps: [], tasks: [], users: [], currentUser: null, toastTimer: null, refreshTimer: null, taskLogTimer: null, taskLogRefreshInProgress: false, activeTaskId: null };
  const byId = (id) => document.getElementById(id);
  const escapeHtml = (value) => String(value).replace(/[&<>"']/g, (char) => ({
    "&": "&amp;", "<": "&lt;", ">": "&gt;", '"': "&quot;", "'": "&#39;",
  })[char]);

  function updateInstallModeNote() {
    const app = state.apps.find((item) => item.id === byId("appId").value);
    byId("install-name-label").textContent = app ? "Location Shortcut" : "Installation Name";
    byId("install-name-hint").textContent = app
      ? "This corresponds to the Location Shortcut field in the setup wizard."
      : "";
    byId("install-mode-note").textContent = !app
      ? "Select an installer package first."
      : "Wizard automation requires the IIS application-pool account to be signed in on the target with the desktop unlocked.";
  }

  function showToast(message) {
    const toast = byId("toast");
    toast.textContent = message;
    toast.className = "toast show";
    clearTimeout(state.toastTimer);
    state.toastTimer = setTimeout(() => { toast.className = "toast"; }, 3200);
  }

  function showError(error) {
    byId("error-panel-message").textContent = error instanceof Error ? error.message : String(error);
    byId("error-panel").hidden = false;
  }

  function getValidationMessage(control) {
    const validity = control.validity;
    if (validity.valueMissing) return "This field is required.";
    if (validity.tooShort) return `Please enter at least ${control.minLength} characters.`;
    if (validity.tooLong) return `Please enter no more than ${control.maxLength} characters.`;
    if (validity.typeMismatch) return `Please enter a valid ${control.type}.`;
    if (validity.patternMismatch) return "Please use the requested format.";
    if (validity.rangeUnderflow) return `Please enter a value of at least ${control.min}.`;
    if (validity.rangeOverflow) return `Please enter a value no greater than ${control.max}.`;
    return "Please enter a valid value.";
  }

  document.querySelectorAll("form").forEach((form) => { form.noValidate = true; });
  document.addEventListener("submit", (event) => {
    const invalidControl = event.target.querySelector(":invalid");
    if (!invalidControl) return;
    event.preventDefault();
    event.stopImmediatePropagation();
    invalidControl.focus();
    showError(new Error(getValidationMessage(invalidControl)));
  }, true);

  async function api(url, options = {}) {
    const method = (options.method || "GET").toUpperCase();
    const requestUrl = new URL(url, window.location.href).href;
    let response;
    try {
      response = await fetch(url, options);
    } catch (error) {
      const detail = error instanceof Error ? error.message : String(error);
      throw new Error(`${method} ${requestUrl}\nNetwork request failed: ${detail}`);
    }
    if (!response.ok) {
      let detail = "";
      const body = await response.text();
      if (body) {
        try {
          detail = JSON.parse(body).error || body;
        } catch {
          detail = body;
        }
      }
      const responseLabel = `HTTP ${response.status} ${response.statusText}`.trim();
      const message = detail ? `${responseLabel}: ${detail}` : responseLabel;
      const error = new Error(`${method} ${requestUrl}\n${message}`);
      error.status = response.status;
      throw error;
    }
    return response.status === 204 ? null : response.json();
  }

  function dateLabel(value) {
    if (!value) return "—";
    return new Intl.DateTimeFormat("en-US", { month: "2-digit", day: "2-digit", hour: "2-digit", minute: "2-digit" }).format(new Date(value));
  }

  function updateRecentInputs(serverId) {
    for (const field of fields) {
      let saved = [];
      try {
        const values = JSON.parse(localStorage.getItem(`installconsumer.recent.${serverId}.${field}`) || "[]");
        if (Array.isArray(values)) saved = values.filter((value) => typeof value === "string").slice(0, 3);
      } catch {}
      if (field === "password") {
        const suggestions = byId("recent-password-suggestions");
        suggestions.replaceChildren(...saved.map((value) => {
          const option = document.createElement("button");
          option.type = "button";
          option.className = "password-suggestion";
          option.setAttribute("role", "option");
          option.textContent = value;
          option.addEventListener("mousedown", (event) => event.preventDefault());
          option.addEventListener("click", () => {
            const input = byId("install-form").elements.password;
            input.value = value;
            input.dispatchEvent(new Event("input", { bubbles: true }));
            suggestions.hidden = true;
            input.focus();
          });
          return option;
        }));
        suggestions.hidden = true;
        continue;
      }
      const datalist = byId(`recent-${field}`);
      if (!datalist) continue;
      datalist.replaceChildren(...saved.map((value) => {
        const option = document.createElement("option");
        option.value = value;
        return option;
      }));
    }
  }

  function saveRecentInputs(serverId, formData) {
    if (!serverId) return;
    for (const field of fields) {
      const rawValue = String(formData.get(field) || "");
      const value = field === "password" ? rawValue : rawValue.trim();
      if (!value) continue;
      const key = `installconsumer.recent.${serverId}.${field}`;
      let previous = [];
      try {
        const values = JSON.parse(localStorage.getItem(key) || "[]");
        if (Array.isArray(values)) previous = values.filter((item) => typeof item === "string");
      } catch {}
      localStorage.setItem(key, JSON.stringify([value, ...previous.filter((item) => item !== value)].slice(0, 3)));
    }
  }

  const passwordInput = byId("install-form").elements.password;
  const passwordSuggestions = byId("recent-password-suggestions");
  passwordInput.addEventListener("focus", () => {
    if (passwordSuggestions.childElementCount) passwordSuggestions.hidden = false;
  });
  passwordInput.addEventListener("click", () => {
    if (passwordSuggestions.childElementCount) passwordSuggestions.hidden = false;
  });
  passwordInput.addEventListener("keydown", (event) => {
    if (event.key === "Escape") passwordSuggestions.hidden = true;
  });
  document.addEventListener("click", (event) => {
    if (!passwordSuggestions.parentElement.contains(event.target)) passwordSuggestions.hidden = true;
  });

  function renderServers() {
    const selected = byId("serverId").value;
    byId("server-count").textContent = String(state.servers.length);
    byId("serverId").innerHTML = `<option value="">Select a server</option>${state.servers.map((server) =>
      `<option value="${escapeHtml(server.id)}">${escapeHtml(server.name)}</option>`).join("")}`;
    if (state.servers.some((server) => server.id === selected)) byId("serverId").value = selected;
    if (!state.servers.length) {
      byId("servers-list").innerHTML = '<div class="empty-state">No servers configured</div>';
    } else {
      byId("servers-list").innerHTML = state.servers.map((server) => {
        const status = server.connectionStatus === "connected"
          ? `WinRM connected · ${escapeHtml(server.remoteMachineName || server.name)}`
          : server.connectionStatus === "failed"
            ? `Connection failed · ${escapeHtml(server.connectionError || "Check WinRM")}`
            : "WinRM not tested";
        return `<div class="config-row"><div class="config-row-main"><strong title="${escapeHtml(server.name)}">${escapeHtml(server.name)}</strong><small>${status}</small></div><div class="row-actions"><button class="icon-button" data-test-server="${escapeHtml(server.id)}" title="Test WinRM connection" aria-label="Test WinRM connection">↻</button><button class="icon-button delete-button" data-delete-server="${escapeHtml(server.id)}" title="Delete server" aria-label="Delete server">×</button></div></div>`;
      }).join("");
    }
  }

  function renderApps() {
    const selected = byId("appId").value;
    byId("app-count").textContent = String(state.apps.length);
    byId("appId").innerHTML = `<option value="">Select an EXE installer</option>${state.apps.map((item) => {
      return `<option value="${escapeHtml(item.id)}">${escapeHtml(item.name)} · ${dateLabel(item.createdAt)}</option>`;
    }).join("")}`;
    if (state.apps.some((item) => item.id === selected)) byId("appId").value = selected;
    updateInstallModeNote();
    byId("apps-list").innerHTML = state.apps.length ? state.apps.map((item) => {
      return `<div class="config-row"><div class="config-row-main"><strong title="${escapeHtml(item.name)}">${escapeHtml(item.name)}</strong><small>Wizard automation · ${dateLabel(item.createdAt)}</small></div><div class="row-actions"><button class="icon-button delete-button" data-delete-app="${escapeHtml(item.id)}" title="Delete installer">×</button></div></div>`;
    }).join("") : '<div class="empty-state">No installers uploaded</div>';
  }

  function renderTasks() {
    byId("task-count").textContent = `${state.tasks.length} tasks`;
    byId("tasks-body").innerHTML = state.tasks.length ? state.tasks.map((task) => {
      const labels = { queued: "Queued", running: "Running", success: "Completed", failed: "Failed" };
      const result = task.status === "failed"
        ? escapeHtml(task.error || `Exit code ${task.exitCode ?? "unknown"}`)
        : task.status === "success" && task.exitCode === 3010
            ? "Installed successfully; target restart required"
          : task.status === "success" && task.exitCode === 1641
              ? "Installed successfully; target is restarting"
            : task.status === "success"
                ? "Installer exited successfully"
              : task.status === "running"
                  ? "Running through WinRM"
                  : "Waiting to start";
      return `<tr><td><span class="task-app" title="${escapeHtml(task.appName)}">${escapeHtml(task.appName)}</span></td><td class="task-server">${escapeHtml(task.serverName)}</td><td>${escapeHtml(task.submittedBy || "Unknown user")}</td><td>${dateLabel(task.createdAt)}</td><td><span class="task-status status-${escapeHtml(task.status)}">${labels[task.status] || escapeHtml(task.status)}</span></td><td>${result}</td></tr>`;
    }).join("") : '<tr><td class="table-empty" colspan="6">No installation tasks yet</td></tr>';
  }

  function renderExecutionConsole() {
    const output = byId("execution-log");
    const status = byId("execution-state");
    let task = state.tasks.find((item) => item.id === state.activeTaskId);
    if (!task) {
      task = state.tasks[0];
      state.activeTaskId = task?.id || null;
    }
    if (!task) {
      status.textContent = "Waiting for an installation task";
      output.textContent = "Waiting for an installation task to be submitted.";
      return;
    }

    const labels = { queued: "Queued", running: "Running", success: "Completed", failed: "Failed" };
    status.textContent = labels[task.status] || task.status;
    const lines = (task.logs || []).map((entry) => {
      const timestamp = new Date(entry.timestamp);
      const time = Number.isNaN(timestamp.getTime())
        ? "--:--:--"
        : new Intl.DateTimeFormat("en-US", { hour: "2-digit", minute: "2-digit", second: "2-digit" }).format(timestamp);
      return `[${time}] ${entry.message}`;
    });
    output.textContent = lines.length
      ? lines.join("\n")
      : "No execution log is available for this task (it may predate this deployment).";
    output.scrollTop = output.scrollHeight;
  }

  function syncTaskLogPolling() {
    const task = state.tasks.find((item) => item.id === state.activeTaskId);
    const isActive = task && (task.status === "queued" || task.status === "running");
    if (isActive && !state.taskLogTimer) {
      state.taskLogTimer = setInterval(async () => {
        if (state.taskLogRefreshInProgress) return;
        state.taskLogRefreshInProgress = true;
        try {
          await runWithToast(refreshTasks);
        } finally {
          state.taskLogRefreshInProgress = false;
        }
      }, 1500);
    } else if (!isActive && state.taskLogTimer) {
      clearInterval(state.taskLogTimer);
      state.taskLogTimer = null;
    }
  }

  async function refreshTasks() {
    state.tasks = await api("/api/tasks");
    renderTasks();
    renderExecutionConsole();
    syncTaskLogPolling();
  }

  async function refresh() {
    [state.servers, state.apps, state.tasks] = await Promise.all([
      api("/api/servers"), api("/api/apps"), api("/api/tasks"),
    ]);
    renderServers();
    renderApps();
    renderTasks();
    renderExecutionConsole();
    syncTaskLogPolling();
  }

  async function refreshUsers() {
    state.users = await api("/api/users");
    byId("users-list").innerHTML = state.users.length ? state.users.map((user) => {
      const isCurrentUser = user.id === state.currentUser.id;
      const role = user.isAdmin ? "Administrator" : "Standard user";
      const deleteButton = isCurrentUser
        ? '<button class="icon-button" disabled title="You cannot delete the account you are signed in with">×</button>'
        : `<button class="icon-button delete-button" data-delete-user="${escapeHtml(user.id)}" title="Delete user">×</button>`;
      return `<div class="config-row"><div class="config-row-main"><strong>${escapeHtml(user.username)}${isCurrentUser ? " (Current account)" : ""}</strong><small>${role} · ${dateLabel(user.createdAt)}</small></div><div class="row-actions">${deleteButton}</div></div>`;
    }).join("") : '<div class="empty-state">No users</div>';
  }

  byId("refresh-tasks").addEventListener("click", async (event) => {
    const button = event.currentTarget;
    button.disabled = true;
    button.textContent = "Refreshing...";
    await runWithToast(async () => {
      await refreshTasks();
      showToast("Task status updated");
    });
    button.disabled = false;
    button.textContent = "↻ Refresh";
  });

  function showLogin() {
    byId("app-shell").classList.add("hidden");
    byId("login-screen").classList.remove("hidden");
    byId("login-form").elements.username.focus();
  }

  function showApplication() {
    byId("login-screen").classList.add("hidden");
    byId("app-shell").classList.remove("hidden");
    byId("profile-name").textContent = state.currentUser.username;
    byId("profile-avatar").textContent = state.currentUser.username.slice(0, 1).toUpperCase();
    byId("sidebar-user").textContent = state.currentUser.username;
    const canManage = state.currentUser.isAdmin && !state.currentUser.mustChangePassword;
    byId("users-nav").classList.toggle("hidden", !canManage);
    byId("configure-nav").classList.toggle("hidden", !canManage);
    byId("error-panel").hidden = true;
  }

  function showPage(pageName) {
    const selectedPage = `${pageName}-page`;
    document.querySelectorAll(".page").forEach((page) => page.classList.toggle("hidden", page.id !== selectedPage));
    const selectedNav = document.querySelector(`.nav-item[data-page="${pageName}"]`);
    document.querySelectorAll(".nav-item").forEach((item) => item.classList.toggle("active", item === selectedNav));
    if (selectedNav) byId("breadcrumb").textContent = selectedNav.dataset.title;
    if (pageName === "users") runWithToast(refreshUsers);
  }

  async function enterApplication(user) {
    state.currentUser = user;
    showApplication();
    if (user.mustChangePassword) {
      showPage("password");
      showToast("Change the temporary password before continuing.");
      return;
    }
    await refresh();
    if (user.isAdmin) await refreshUsers();
    if (state.refreshTimer) clearInterval(state.refreshTimer);
    state.refreshTimer = setInterval(() => runWithToast(refresh), 5000);
  }

  async function runWithToast(work) {
    try { await work(); } catch (error) {
      if (error.status === 401 && state.currentUser) {
        state.currentUser = null;
        if (state.refreshTimer) clearInterval(state.refreshTimer);
        if (state.taskLogTimer) clearInterval(state.taskLogTimer);
        state.taskLogTimer = null;
        showLogin();
      }
      showError(error);
    }
  }

  byId("login-form").addEventListener("submit", async (event) => {
    event.preventDefault();
    const form = event.currentTarget;
    const button = form.querySelector('button[type="submit"]');
    button.disabled = true;
    const values = new FormData(form);
    try {
      const user = await api("/api/auth/login", {
        method: "POST",
        headers: { "content-type": "application/json" },
        body: JSON.stringify({
          username: values.get("username"),
          password: values.get("password"),
        }),
      });
      form.reset();
      await enterApplication(user);
      if (!user.mustChangePassword) showToast(`Signed in as ${user.username}`);
    } catch (error) {
      showError(error);
    } finally {
      button.disabled = false;
    }
  });

  byId("logout-button").addEventListener("click", async () => {
    await runWithToast(async () => {
      await api("/api/auth/logout", { method: "POST" });
      state.currentUser = null;
      if (state.refreshTimer) clearInterval(state.refreshTimer);
      if (state.taskLogTimer) clearInterval(state.taskLogTimer);
      state.taskLogTimer = null;
      showLogin();
    });
  });

  document.querySelectorAll(".nav-item").forEach((button) => {
    button.addEventListener("click", () => {
      showPage(button.dataset.page);
    });
  });

  byId("user-form").addEventListener("submit", async (event) => {
    event.preventDefault();
    const form = event.currentTarget;
    const button = form.querySelector('button[type="submit"]');
    button.disabled = true;
    const values = new FormData(form);
    await runWithToast(async () => {
      await api("/api/users", {
        method: "POST",
        headers: { "content-type": "application/json" },
        body: JSON.stringify({
          username: values.get("username"),
        }),
      });
      form.reset();
      await refreshUsers();
      showToast(`User added. Temporary password: ${defaultNewUserPassword}. It must be changed at first sign-in.`);
    });
    button.disabled = false;
  });

  byId("password-form").addEventListener("submit", async (event) => {
    event.preventDefault();
    const form = event.currentTarget;
    const button = form.querySelector('button[type="submit"]');
    const values = new FormData(form);
    if (values.get("newPassword") !== values.get("confirmPassword")) {
      showError(new Error("The new passwords do not match."));
      return;
    }
    button.disabled = true;
    await runWithToast(async () => {
      await api("/api/auth/password", {
        method: "POST",
        headers: { "content-type": "application/json" },
        body: JSON.stringify({
          currentPassword: values.get("currentPassword"),
          newPassword: values.get("newPassword"),
        }),
      });
      form.reset();
      state.currentUser.mustChangePassword = false;
      await enterApplication(state.currentUser);
      showPage("operate");
      showToast("Password changed");
    });
    button.disabled = false;
  });

  byId("serverId").addEventListener("change", (event) => updateRecentInputs(event.target.value));
  byId("appId").addEventListener("change", updateInstallModeNote);
  byId("install-form").addEventListener("submit", async (event) => {
    event.preventDefault();
    const form = event.currentTarget;
    const button = form.querySelector('button[type="submit"]');
    button.disabled = true;
    const formData = new FormData(form);
    const payload = Object.fromEntries(formData.entries());
    payload.serverId = byId("serverId").value;
    payload.appId = byId("appId").value;
    await runWithToast(async () => {
      const result = await api("/api/install-tasks", {
        method: "POST",
        headers: { "content-type": "application/json" },
        body: JSON.stringify(payload),
      });
      state.activeTaskId = result.id;
      byId("execution-state").textContent = "Task submitted";
      byId("execution-log").textContent = "Task submitted; waiting for a worker.";
      saveRecentInputs(payload.serverId, formData);
      updateRecentInputs(payload.serverId);
      form.elements.password.value = "";
      await refresh();
      showToast(`Installation task submitted: ${result.id.slice(0, 8)}`);
    });
    button.disabled = false;
  });

  byId("server-form").addEventListener("submit", async (event) => {
    event.preventDefault();
    const form = event.currentTarget;
    const button = form.querySelector('button[type="submit"]');
    button.disabled = true;
    await runWithToast(async () => {
      const result = await api("/api/servers", {
        method: "POST",
        headers: { "content-type": "application/json" },
        body: JSON.stringify({ name: new FormData(form).get("name") }),
      });
      form.reset();
      await refresh();
      showToast(`WinRM connection succeeded: ${result.server.remoteMachineName}`);
    });
    button.disabled = false;
  });

  byId("dismiss-error").addEventListener("click", () => {
    byId("error-panel").hidden = true;
  });

  byId("exe-file").addEventListener("change", (event) => {
    byId("file-name").textContent = event.target.files[0]?.name || "Choose or drop an EXE file";
  });
  const uploadZone = document.querySelector(".upload-zone");
  uploadZone.addEventListener("dragover", (event) => {
    event.preventDefault();
    uploadZone.classList.add("dragging");
  });
  uploadZone.addEventListener("dragleave", () => uploadZone.classList.remove("dragging"));
  uploadZone.addEventListener("drop", (event) => {
    event.preventDefault();
    uploadZone.classList.remove("dragging");
    if (!event.dataTransfer.files.length) return;
    byId("exe-file").files = event.dataTransfer.files;
    byId("exe-file").dispatchEvent(new Event("change", { bubbles: true }));
  });
  byId("app-form").addEventListener("submit", async (event) => {
    event.preventDefault();
    const form = event.currentTarget;
    const button = form.querySelector('button[type="submit"]');
    button.disabled = true;
    await runWithToast(async () => {
      const data = new FormData(form);
      const uploaded = await api("/api/apps", { method: "POST", body: data });
      form.reset();
      byId("file-name").textContent = "Choose or drop an EXE file";
      await refresh();
      byId("appId").value = uploaded.id;
      updateInstallModeNote();
      showToast("Installer uploaded and selected (wizard automation)");
    });
    button.disabled = false;
  });

  document.addEventListener("click", (event) => {
    const deleteServer = event.target.closest("[data-delete-server]");
    const testServer = event.target.closest("[data-test-server]");
    const deleteApp = event.target.closest("[data-delete-app]");
    const deleteUser = event.target.closest("[data-delete-user]");
    if (deleteServer) runWithToast(async () => {
      if (!confirm("Delete this server? It cannot be deleted while tasks are queued or running.")) return;
      await api(`/api/servers/${encodeURIComponent(deleteServer.dataset.deleteServer)}`, { method: "DELETE" });
      await refresh();
      showToast("Server deleted");
    });
    if (testServer) runWithToast(async () => {
      testServer.disabled = true;
      try {
        const result = await api(`/api/servers/${encodeURIComponent(testServer.dataset.testServer)}/test`, { method: "POST" });
        await refresh();
        showToast(`WinRM connection succeeded: ${result.machineName}`);
      } finally {
        testServer.disabled = false;
      }
    });
    if (deleteApp) runWithToast(async () => {
      if (!confirm("Delete this installer? It cannot be deleted while tasks are queued or running.")) return;
      await api(`/api/apps/${encodeURIComponent(deleteApp.dataset.deleteApp)}`, { method: "DELETE" });
      await refresh();
      showToast("Installer deleted");
    });
    if (deleteUser) runWithToast(async () => {
      if (!confirm("Delete this user? They will no longer be able to sign in.")) return;
      await api(`/api/users/${encodeURIComponent(deleteUser.dataset.deleteUser)}`, { method: "DELETE" });
      await refreshUsers();
      showToast("User deleted");
    });
  });

  async function initialize() {
    try {
      await enterApplication(await api("/api/auth/me"));
    } catch (error) {
      showLogin();
      if (error.status !== 401) showError(error);
    }
  }

  initialize();
})();
