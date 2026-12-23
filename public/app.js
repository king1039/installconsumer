(() => {
  const fields = ["installName", "brokerUrl", "username", "password", "datasource", "databaseName", "databaseSchema", "sourceQueue"];
  const state = { servers: [], apps: [], tasks: [], users: [], currentUser: null, toastTimer: null, refreshTimer: null, taskLogTimer: null, taskLogRefreshInProgress: false, activeTaskId: null };
  const byId = (id) => document.getElementById(id);
  const escapeHtml = (value) => String(value).replace(/[&<>"']/g, (char) => ({
    "&": "&amp;", "<": "&lt;", ">": "&gt;", '"': "&quot;", "'": "&#39;",
  })[char]);

  function updateExecutionModeHelp() {
    const interactive = byId("execution-mode").value === "interactiveWizard";
    const argsTemplate = document.querySelector('#app-form [name="argsTemplate"]');
    argsTemplate.disabled = interactive;
    if (interactive) argsTemplate.value = "";
    byId("args-template-field").classList.toggle("hidden", interactive);
    byId("execution-mode-hint").textContent = interactive
      ? "仅适用于已适配的 PasuConsumer 向导；目标机上 IIS 应用程序池账号必须已登录，且桌面保持解锁。"
      : "每行填写一个厂商文档规定的静默命令行参数。";
  }

  function updateInstallModeNote() {
    const app = state.apps.find((item) => item.id === byId("appId").value);
    const interactive = app?.executionMode === "interactiveWizard";
    byId("install-name-label").textContent = interactive ? "Location Shortcut" : "安装后的名称";
    byId("install-name-hint").textContent = interactive
      ? "交互向导中对应 Location Shortcut 字段。"
      : "";
    byId("install-mode-note").textContent = !app
      ? "请先选择安装包。"
      : interactive
        ? "交互式模式要求目标机上 IIS 应用程序池账号已登录，且桌面保持解锁。"
        : "静默模式要求安装包支持厂商提供的静默参数。";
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

  async function api(url, options = {}) {
    const method = (options.method || "GET").toUpperCase();
    const requestUrl = new URL(url, window.location.href).href;
    let response;
    try {
      response = await fetch(url, options);
    } catch (error) {
      const detail = error instanceof Error ? error.message : String(error);
      throw new Error(`${method} ${requestUrl}\n网络请求失败：${detail}`);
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
    return new Intl.DateTimeFormat("zh-CN", { month: "2-digit", day: "2-digit", hour: "2-digit", minute: "2-digit" }).format(new Date(value));
  }

  function updateRecentInputs(serverId) {
    for (const field of fields) {
      const datalist = byId(`recent-${field}`);
      if (!datalist) continue;
      let saved = [];
      if (field !== "password") {
        try { saved = JSON.parse(localStorage.getItem(`installconsumer.recent.${serverId}.${field}`) || "[]"); } catch {}
      }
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
      if (field === "password") continue;
      const value = String(formData.get(field) || "").trim();
      if (!value) continue;
      const key = `installconsumer.recent.${serverId}.${field}`;
      let previous = [];
      try { previous = JSON.parse(localStorage.getItem(key) || "[]"); } catch {}
      localStorage.setItem(key, JSON.stringify([value, ...previous.filter((item) => item !== value)].slice(0, 3)));
    }
  }

  function renderServers() {
    const selected = byId("serverId").value;
    byId("server-count").textContent = String(state.servers.length);
    byId("serverId").innerHTML = `<option value="">选择要安装的 Server</option>${state.servers.map((server) =>
      `<option value="${escapeHtml(server.id)}">${escapeHtml(server.name)}</option>`).join("")}`;
    if (state.servers.some((server) => server.id === selected)) byId("serverId").value = selected;
    if (!state.servers.length) {
      byId("servers-list").innerHTML = '<div class="empty-state">还没有配置 Server</div>';
    } else {
      byId("servers-list").innerHTML = state.servers.map((server) => {
        const status = server.connectionStatus === "connected"
          ? `WinRM 已连接 · ${escapeHtml(server.remoteMachineName || server.name)}`
          : server.connectionStatus === "failed"
            ? `连接失败 · ${escapeHtml(server.connectionError || "请检查 WinRM")}`
            : "尚未测试 WinRM";
        return `<div class="config-row"><div class="config-row-main"><strong title="${escapeHtml(server.name)}">${escapeHtml(server.name)}</strong><small>${status}</small></div><div class="row-actions"><button class="icon-button" data-test-server="${escapeHtml(server.id)}" title="测试 WinRM 连接" aria-label="测试 WinRM 连接">↻</button><button class="icon-button delete-button" data-delete-server="${escapeHtml(server.id)}" title="删除 Server" aria-label="删除 Server">×</button></div></div>`;
      }).join("");
    }
  }

  function renderApps() {
    const selected = byId("appId").value;
    byId("app-count").textContent = String(state.apps.length);
    byId("appId").innerHTML = `<option value="">选择要安装的 EXE 文件</option>${state.apps.map((item) => {
      const modeLabel = item.executionMode === "interactiveWizard"
        ? "PasuConsumer 向导"
        : `${item.argsTemplate.length} 个静默参数`;
      return `<option value="${escapeHtml(item.id)}">${escapeHtml(item.name)} · ${modeLabel} · ${dateLabel(item.createdAt)}</option>`;
    }).join("")}`;
    if (state.apps.some((item) => item.id === selected)) byId("appId").value = selected;
    updateInstallModeNote();
    byId("apps-list").innerHTML = state.apps.length ? state.apps.map((item) => {
      const modeLabel = item.executionMode === "interactiveWizard"
        ? "PasuConsumer 向导自动填值"
        : `${item.argsTemplate.length} 个静默参数模板行`;
      return `<div class="config-row"><div class="config-row-main"><strong title="${escapeHtml(item.name)}">${escapeHtml(item.name)}</strong><small>${modeLabel} · ${dateLabel(item.createdAt)}</small></div><div class="row-actions"><button class="icon-button delete-button" data-delete-app="${escapeHtml(item.id)}" title="删除安装包">×</button></div></div>`;
    }).join("") : '<div class="empty-state">还没有上传安装包</div>';
  }

  function renderTasks() {
    byId("task-count").textContent = `${state.tasks.length} 个任务`;
    byId("tasks-body").innerHTML = state.tasks.length ? state.tasks.map((task) => {
      const labels = { queued: "排队中", running: "执行中", success: "已完成", failed: "失败" };
      const result = task.status === "failed"
        ? escapeHtml(task.error || `退出码 ${task.exitCode ?? "未知"}`)
        : task.status === "success" && task.exitCode === 3010
          ? "安装成功，需要重启目标机"
          : task.status === "success" && task.exitCode === 1641
            ? "安装成功，目标机正在重启"
            : task.status === "success"
              ? "安装程序已正常退出"
              : task.status === "running"
                ? "正在通过 WinRM 执行"
                : "等待执行";
      return `<tr><td><span class="task-app" title="${escapeHtml(task.appName)}">${escapeHtml(task.appName)}</span></td><td class="task-server">${escapeHtml(task.serverName)}</td><td>${escapeHtml(task.submittedBy || "未知用户")}</td><td>${dateLabel(task.createdAt)}</td><td><span class="task-status status-${escapeHtml(task.status)}">${labels[task.status] || escapeHtml(task.status)}</span></td><td>${result}</td></tr>`;
    }).join("") : '<tr><td class="table-empty" colspan="6">暂无安装任务</td></tr>';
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
      status.textContent = "等待安装任务";
      output.textContent = "等待提交安装任务。";
      return;
    }

    const labels = { queued: "排队中", running: "执行中", success: "已完成", failed: "失败" };
    status.textContent = labels[task.status] || task.status;
    const lines = (task.logs || []).map((entry) => {
      const timestamp = new Date(entry.timestamp);
      const time = Number.isNaN(timestamp.getTime())
        ? "--:--:--"
        : new Intl.DateTimeFormat("zh-CN", { hour: "2-digit", minute: "2-digit", second: "2-digit" }).format(timestamp);
      return `[${time}] ${entry.message}`;
    });
    output.textContent = lines.length
      ? lines.join("\n")
      : "该任务尚无执行日志（可能是部署前创建的历史任务）。";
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
      const role = user.isAdmin ? "管理员" : "普通用户";
      const deleteButton = isCurrentUser
        ? '<button class="icon-button" disabled title="不能删除当前登录账号">×</button>'
        : `<button class="icon-button delete-button" data-delete-user="${escapeHtml(user.id)}" title="删除用户">×</button>`;
      return `<div class="config-row"><div class="config-row-main"><strong>${escapeHtml(user.username)}${isCurrentUser ? "（当前账号）" : ""}</strong><small>${role} · ${dateLabel(user.createdAt)}</small></div><div class="row-actions">${deleteButton}</div></div>`;
    }).join("") : '<div class="empty-state">暂无用户</div>';
  }

  byId("refresh-tasks").addEventListener("click", async (event) => {
    const button = event.currentTarget;
    button.disabled = true;
    button.textContent = "刷新中…";
    await runWithToast(async () => {
      await refreshTasks();
      showToast("任务状态已更新");
    });
    button.disabled = false;
    button.textContent = "↻ 刷新";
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
      showToast("首次登录请先修改初始密码");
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
      if (!user.mustChangePassword) showToast(`已登录：${user.username}`);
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
          password: values.get("password"),
        }),
      });
      form.reset();
      await refreshUsers();
      showToast("用户已添加");
    });
    button.disabled = false;
  });

  byId("password-form").addEventListener("submit", async (event) => {
    event.preventDefault();
    const form = event.currentTarget;
    const button = form.querySelector('button[type="submit"]');
    const values = new FormData(form);
    if (values.get("newPassword") !== values.get("confirmPassword")) {
      showError(new Error("两次输入的新密码不一致。"));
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
      showToast("密码已修改");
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
      byId("execution-state").textContent = "任务已提交";
      byId("execution-log").textContent = "任务已提交，等待后台执行器领取。";
      saveRecentInputs(payload.serverId, formData);
      form.elements.password.value = "";
      await refresh();
      showToast(`安装任务已提交：${result.id.slice(0, 8)}`);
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
      showToast(`WinRM 连接成功：${result.server.remoteMachineName}`);
    });
    button.disabled = false;
  });

  byId("dismiss-error").addEventListener("click", () => {
    byId("error-panel").hidden = true;
  });

  byId("exe-file").addEventListener("change", (event) => {
    byId("file-name").textContent = event.target.files[0]?.name || "选择或拖放 EXE 文件";
  });
  byId("execution-mode").addEventListener("change", updateExecutionModeHelp);
  updateExecutionModeHelp();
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
      byId("file-name").textContent = "选择或拖放 EXE 文件";
      updateExecutionModeHelp();
      await refresh();
      byId("appId").value = uploaded.id;
      updateInstallModeNote();
      showToast(uploaded.executionMode === "interactiveWizard"
        ? "交互式安装包上传成功，已选中新版本"
        : `安装包上传成功，已选中新版本（${uploaded.argsTemplate.length} 个参数）`);
    });
    button.disabled = false;
  });

  document.addEventListener("click", (event) => {
    const deleteServer = event.target.closest("[data-delete-server]");
    const testServer = event.target.closest("[data-test-server]");
    const deleteApp = event.target.closest("[data-delete-app]");
    const deleteUser = event.target.closest("[data-delete-user]");
    if (deleteServer) runWithToast(async () => {
      if (!confirm("确定删除此 Server？已排队或执行中的任务会阻止删除。")) return;
      await api(`/api/servers/${encodeURIComponent(deleteServer.dataset.deleteServer)}`, { method: "DELETE" });
      await refresh();
      showToast("Server 已删除");
    });
    if (testServer) runWithToast(async () => {
      testServer.disabled = true;
      try {
        const result = await api(`/api/servers/${encodeURIComponent(testServer.dataset.testServer)}/test`, { method: "POST" });
        await refresh();
        showToast(`WinRM 连接成功：${result.machineName}`);
      } finally {
        testServer.disabled = false;
      }
    });
    if (deleteApp) runWithToast(async () => {
      if (!confirm("确定删除此安装包？已排队或执行中的任务会阻止删除。")) return;
      await api(`/api/apps/${encodeURIComponent(deleteApp.dataset.deleteApp)}`, { method: "DELETE" });
      await refresh();
      showToast("安装包已删除");
    });
    if (deleteUser) runWithToast(async () => {
      if (!confirm("确定删除此用户？该用户将无法继续登录。")) return;
      await api(`/api/users/${encodeURIComponent(deleteUser.dataset.deleteUser)}`, { method: "DELETE" });
      await refreshUsers();
      showToast("用户已删除");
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
