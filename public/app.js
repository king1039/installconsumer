(() => {
  const tokenKey = "installconsumer.adminToken";
  const fields = ["installName", "brokerUrl", "username", "password", "datasource", "databaseName", "databaseSchema", "sourceQueue"];
  const state = { servers: [], apps: [], tasks: [], newServerConfig: null, toastTimer: null };
  const byId = (id) => document.getElementById(id);
  const escapeHtml = (value) => String(value).replace(/[&<>"']/g, (char) => ({
    "&": "&amp;", "<": "&lt;", ">": "&gt;", '"': "&quot;", "'": "&#39;",
  })[char]);

  function showToast(message, isError = false) {
    const toast = byId("toast");
    toast.textContent = message;
    toast.className = `toast show${isError ? " error" : ""}`;
    clearTimeout(state.toastTimer);
    state.toastTimer = setTimeout(() => { toast.className = "toast"; }, 3200);
  }

  async function api(url, options = {}) {
    const headers = { "x-admin-token": sessionStorage.getItem(tokenKey) || "", ...(options.headers || {}) };
    const response = await fetch(url, { ...options, headers });
    if (response.status === 401) {
      sessionStorage.removeItem(tokenKey);
      byId("auth-modal").classList.remove("hidden");
      throw new Error("管理员令牌无效，请重新登录。");
    }
    if (!response.ok) {
      let message = `请求失败 (${response.status})`;
      try { message = (await response.json()).error || message; } catch {}
      throw new Error(message);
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
        const online = server.lastSeenAt && Date.now() - new Date(server.lastSeenAt).getTime() < 20000;
        return `<div class="config-row"><div class="config-row-main"><strong title="${escapeHtml(server.name)}">${escapeHtml(server.name)}</strong><small>${online ? "代理在线" : "等待代理连接"}</small></div><div class="row-actions"><button class="icon-button delete-button" data-delete-server="${escapeHtml(server.id)}" title="删除 Server">×</button></div></div>`;
      }).join("");
    }
    byId("server-status").innerHTML = state.servers.length ? state.servers.map((server) => {
      const online = server.lastSeenAt && Date.now() - new Date(server.lastSeenAt).getTime() < 20000;
      return `<div class="server-line"><div><strong title="${escapeHtml(server.name)}">${escapeHtml(server.name)}</strong><small>${online ? `最近连接 ${dateLabel(server.lastSeenAt)}` : "等待代理连接"}</small></div><span class="${online ? "online" : "offline"}">${online ? "● 在线" : "○ 离线"}</span></div>`;
    }).join("") : '<div class="empty-state compact">添加服务器并安装代理后，状态将在此显示。</div>';
  }

  function renderApps() {
    const selected = byId("appId").value;
    byId("app-count").textContent = String(state.apps.length);
    byId("appId").innerHTML = `<option value="">选择要安装的 EXE 文件</option>${state.apps.map((item) =>
      `<option value="${escapeHtml(item.id)}">${escapeHtml(item.name)}</option>`).join("")}`;
    if (state.apps.some((item) => item.id === selected)) byId("appId").value = selected;
    byId("apps-list").innerHTML = state.apps.length ? state.apps.map((item) =>
      `<div class="config-row"><div class="config-row-main"><strong title="${escapeHtml(item.name)}">${escapeHtml(item.name)}</strong><small>${item.argsTemplate.length} 个参数模板行 · ${dateLabel(item.createdAt)}</small></div><div class="row-actions"><button class="icon-button delete-button" data-delete-app="${escapeHtml(item.id)}" title="删除安装包">×</button></div></div>`).join("") : '<div class="empty-state">还没有上传安装包</div>';
  }

  function renderTasks() {
    byId("task-count").textContent = `${state.tasks.length} 个任务`;
    byId("tasks-body").innerHTML = state.tasks.length ? state.tasks.map((task) => {
      const labels = { queued: "排队中", running: "执行中", success: "已完成", failed: "失败" };
      return `<tr><td><span class="task-app" title="${escapeHtml(task.appName)}">${escapeHtml(task.appName)}</span></td><td class="task-server">${escapeHtml(task.serverName)}</td><td>${dateLabel(task.createdAt)}</td><td><span class="task-status status-${escapeHtml(task.status)}">${labels[task.status] || escapeHtml(task.status)}</span></td><td>${task.status === "failed" ? escapeHtml(task.error || `退出码 ${task.exitCode ?? "未知"}`) : task.status === "success" ? "安装程序已正常退出" : "等待代理执行"}</td></tr>`;
    }).join("") : '<tr><td class="table-empty" colspan="5">暂无安装任务</td></tr>';
  }

  async function refresh() {
    [state.servers, state.apps, state.tasks] = await Promise.all([
      api("/api/servers"), api("/api/apps"), api("/api/tasks"),
    ]);
    renderServers();
    renderApps();
    renderTasks();
  }

  async function runWithToast(work) {
    try { await work(); } catch (error) {
      if (error.message !== "管理员令牌无效，请重新登录。") showToast(error.message, true);
    }
  }

  document.querySelectorAll(".nav-item").forEach((button) => {
    button.addEventListener("click", () => {
      document.querySelectorAll(".nav-item").forEach((item) => item.classList.toggle("active", item === button));
      const configure = button.dataset.page === "configure";
      byId("operate-page").classList.toggle("hidden", configure);
      byId("configure-page").classList.toggle("hidden", !configure);
      byId("breadcrumb").textContent = configure ? "配置管理" : "安装操作";
    });
  });

  byId("serverId").addEventListener("change", (event) => updateRecentInputs(event.target.value));
  byId("install-form").addEventListener("submit", async (event) => {
    event.preventDefault();
    const button = event.currentTarget.querySelector('button[type="submit"]');
    button.disabled = true;
    const formData = new FormData(event.currentTarget);
    const payload = Object.fromEntries(formData.entries());
    payload.serverId = byId("serverId").value;
    payload.appId = byId("appId").value;
    await runWithToast(async () => {
      const result = await api("/api/install-tasks", {
        method: "POST",
        headers: { "content-type": "application/json" },
        body: JSON.stringify(payload),
      });
      saveRecentInputs(payload.serverId, formData);
      event.currentTarget.elements.password.value = "";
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
      state.newServerConfig = {
        serverId: result.server.id,
        apiBase: window.location.origin,
        token: result.agentToken,
      };
      byId("server-modal").classList.remove("hidden");
      form.reset();
      await refresh();
    });
    button.disabled = false;
  });

  byId("download-agent-config").addEventListener("click", () => {
    if (!state.newServerConfig) return;
    const blob = new Blob([JSON.stringify(state.newServerConfig, null, 2)], { type: "application/json" });
    const link = document.createElement("a");
    link.href = URL.createObjectURL(blob);
    link.download = "agent-config.json";
    link.click();
    URL.revokeObjectURL(link.href);
  });
  byId("close-server-modal").addEventListener("click", () => {
    byId("server-modal").classList.add("hidden");
    state.newServerConfig = null;
  });

  byId("exe-file").addEventListener("change", (event) => {
    byId("file-name").textContent = event.target.files[0]?.name || "选择或拖放 EXE 文件";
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
      await api("/api/apps", { method: "POST", body: data });
      form.reset();
      byId("file-name").textContent = "选择或拖放 EXE 文件";
      await refresh();
      showToast("安装包上传成功");
    });
    button.disabled = false;
  });

  document.addEventListener("click", (event) => {
    const deleteServer = event.target.closest("[data-delete-server]");
    const deleteApp = event.target.closest("[data-delete-app]");
    if (deleteServer) runWithToast(async () => {
      if (!confirm("确定删除此 Server？已排队或执行中的任务会阻止删除。")) return;
      await api(`/api/servers/${encodeURIComponent(deleteServer.dataset.deleteServer)}`, { method: "DELETE" });
      await refresh();
      showToast("Server 已删除");
    });
    if (deleteApp) runWithToast(async () => {
      if (!confirm("确定删除此安装包？已排队或执行中的任务会阻止删除。")) return;
      await api(`/api/apps/${encodeURIComponent(deleteApp.dataset.deleteApp)}`, { method: "DELETE" });
      await refresh();
      showToast("安装包已删除");
    });
  });

  byId("auth-form").addEventListener("submit", async (event) => {
    event.preventDefault();
    const token = byId("admin-token").value;
    sessionStorage.setItem(tokenKey, token);
    try {
      await api("/api/status");
      byId("auth-error").textContent = "";
      byId("admin-token").value = "";
      byId("auth-modal").classList.add("hidden");
      await refresh();
    } catch (error) {
      byId("auth-error").textContent = error.message;
    }
  });
  byId("logout").addEventListener("click", () => {
    sessionStorage.removeItem(tokenKey);
    byId("auth-modal").classList.remove("hidden");
    byId("admin-token").focus();
  });

  if (sessionStorage.getItem(tokenKey)) {
    runWithToast(async () => {
      await api("/api/status");
      byId("auth-modal").classList.add("hidden");
      await refresh();
    });
  } else {
    byId("auth-modal").classList.remove("hidden");
  }
  setInterval(() => {
    if (!byId("auth-modal").classList.contains("hidden")) return;
    runWithToast(refresh);
  }, 5000);
})();
