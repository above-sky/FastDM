const DEFAULT_SETTINGS = {
  enabled: true,
  showBadge: true,
  closeAfterOpen: true,
  darkMode: false,
  bridgePort: 16888,
  bridgeToken: "",
  minSizeMb: 0,
  extWhitelist: "",
  extBlacklist: "html,htm,torrent",
  siteWhitelist: "",
  desktopBlockedSites: [],
  desktopBypassKey: "Alt"
};

const ACTIVE_STATUSES = new Set(["Downloading", "Connecting", "Reconnecting", "Queued"]);
const PAUSED_STATUSES = new Set(["Paused", "Error"]);
const PER_FILE_ICON_EXTS = new Set(["exe", "msi", "ico", "lnk", "scr", "cpl"]);
const iconUrlCache = new Map();

const state = {
  port: DEFAULT_SETTINGS.bridgePort,
  token: "",
  showBadge: true,
  closeAfterOpen: true,
  darkMode: false,
  activeTab: "tasks",
  filter: "all",
  search: "",
  connected: false,
  connectionError: "",
  authError: false,
  tasks: [],
  summary: {
    active: 0,
    queued: 0,
    completed: 0,
    pausedOrError: 0,
    totalCount: 0,
    totalSpeedBytesPerSec: 0
  },
  pendingDeleteTaskId: null,
  busyTaskIds: new Set(),
  pollingTimer: null,
  isFetchingTasks: false
};

// Topbar & Tabs
const connDot = document.getElementById("connDot");
const connSummary = document.getElementById("connSummary");
const newDownloadBtn = document.getElementById("newDownloadBtn");
const openMainBtn = document.getElementById("openMainBtn");
const themeToggleBtn = document.getElementById("themeToggleBtn");
const tabTasksBtn = document.getElementById("tabTasksBtn");
const tabSettingsBtn = document.getElementById("tabSettingsBtn");
const tasksCountPill = document.getElementById("tasksCountPill");
const tasksPanel = document.getElementById("tasksPanel");
const settingsPanel = document.getElementById("settingsPanel");

// Tasks panel
const searchInput = document.getElementById("searchInput");
const pauseAllBtn = document.getElementById("pauseAllBtn");
const resumeAllBtn = document.getElementById("resumeAllBtn");
const clearCompletedBtn = document.getElementById("clearCompletedBtn");
const filterChips = Array.from(document.querySelectorAll(".filter-chip"));
const cntAll = document.getElementById("cntAll");
const cntActive = document.getElementById("cntActive");
const cntCompleted = document.getElementById("cntCompleted");
const cntPaused = document.getElementById("cntPaused");
const taskListEl = document.getElementById("taskList");

// Settings panel
const enabledEl = document.getElementById("enabled");
const showBadgeEl = document.getElementById("showBadge");
const closeAfterOpenEl = document.getElementById("closeAfterOpen");
const portEl = document.getElementById("bridgePort");
const tokenEl = document.getElementById("bridgeToken");
const minSizeEl = document.getElementById("minSizeMb");
const extWhiteEl = document.getElementById("extWhitelist");
const extBlackEl = document.getElementById("extBlacklist");
const siteWhiteEl = document.getElementById("siteWhitelist");
const statusBox = document.getElementById("statusBox");
const desktopRulesBox = document.getElementById("desktopRulesBox");
const saveBtn = document.getElementById("saveBtn");
const pingBtn = document.getElementById("pingBtn");

// Toast
const toastEl = document.getElementById("toast");
let toastTimer = null;

function showToast(text) {
  toastEl.textContent = text;
  toastEl.classList.add("show");
  if (toastTimer) clearTimeout(toastTimer);
  toastTimer = setTimeout(() => {
    toastEl.classList.remove("show");
  }, 2200);
}

function formatBytes(bytes) {
  const units = ["B", "KB", "MB", "GB", "TB"];
  let value = Math.max(0, Number(bytes) || 0);
  let idx = 0;
  while (value >= 1024 && idx < units.length - 1) {
    value /= 1024;
    idx++;
  }
  return idx === 0 ? `${Math.round(value)} B` : `${value.toFixed(2)} ${units[idx]}`;
}

function formatDuration(seconds) {
  const sec = Number(seconds);
  if (!Number.isFinite(sec) || sec <= 0) return "";
  if (sec < 0.1) return `${sec.toFixed(2)}s`;
  if (sec < 60) return `${sec.toFixed(1)}s`;
  const total = Math.floor(sec);
  const h = Math.floor(total / 3600);
  const m = Math.floor((total % 3600) / 60);
  const s = total % 60;
  if (h > 0) return `${h}h ${String(m).padStart(2, "0")}m ${String(s).padStart(2, "0")}s`;
  return `${m}m ${String(s).padStart(2, "0")}s`;
}

function formatEta(seconds) {
  const sec = Number(seconds);
  if (!Number.isFinite(sec) || sec < 0) return "";
  const capped = Math.min(sec, 99 * 3600);
  const total = Math.floor(capped);
  const h = Math.floor(total / 3600);
  const m = Math.floor((total % 3600) / 60);
  const s = total % 60;
  if (h > 0) return `剩余 ${h}h ${String(m).padStart(2, "0")}m`;
  if (m > 0) return `剩余 ${m}m ${String(s).padStart(2, "0")}s`;
  return `剩余 ${s}s`;
}

function getFileTypeTag(fileName) {
  const name = String(fileName || "");
  const dot = name.lastIndexOf(".");
  if (dot <= 0 || dot === name.length - 1) return "FILE";
  const ext = name.slice(dot + 1).toUpperCase().replace(/[^A-Z0-9]/g, "");
  if (!ext) return "FILE";
  return ext.length > 4 ? ext.slice(0, 4) : ext;
}

function getIconCacheKey(task) {
  const name = String(task.fileName || "");
  const dot = name.lastIndexOf(".");
  const ext = dot > 0 && dot < name.length - 1 ? name.slice(dot + 1).toLowerCase() : "bin";
  if (task.status === "Completed" && task.fileExists !== false && PER_FILE_ICON_EXTS.has(ext)) {
    return `task:${task.id}`;
  }
  return `ext:${ext}`;
}

function ensureTaskIconLoaded(task, cacheKey) {
  if (iconUrlCache.has(cacheKey)) return;
  iconUrlCache.set(cacheKey, "pending");

  const params = new URLSearchParams();
  if (task.id) params.set("taskId", task.id);
  if (task.fileName) params.set("fileName", task.fileName);

  const headers = {};
  if (state.token) headers["X-FastDM-Token"] = state.token;

  fetch(`http://127.0.0.1:${state.port}/api/icon?${params.toString()}`, { headers })
    .then((resp) => (resp.ok ? resp.blob() : null))
    .then((blob) => {
      if (!blob || blob.size === 0) {
        iconUrlCache.set(cacheKey, "failed");
        return;
      }
      const objectUrl = URL.createObjectURL(blob);
      iconUrlCache.set(cacheKey, objectUrl);
      const slots = taskListEl.querySelectorAll(`[data-icon-key="${CSS.escape(cacheKey)}"]`);
      for (const slot of slots) {
        const img = document.createElement("img");
        img.className = "file-icon-img";
        img.src = objectUrl;
        img.alt = "";
        slot.replaceChildren(img);
      }
    })
    .catch(() => {
      iconUrlCache.set(cacheKey, "failed");
    });
}

function applyThemeUi() {
  document.body.classList.toggle("dark", state.darkMode);
  if (themeToggleBtn) {
    themeToggleBtn.textContent = state.darkMode ? "浅色" : "深色";
  }
}

function getStatusClass(status) {
  switch (status) {
    case "Downloading":
    case "Connecting":
    case "Reconnecting":
      return "downloading";
    case "Queued":
      return "queued";
    case "Completed":
      return "completed";
    case "Error":
      return "error";
    default:
      return "paused";
  }
}

function getHostFromUrl(url) {
  try {
    return new URL(url).hostname || "";
  } catch (_err) {
    return "";
  }
}

function notifyBadge(count) {
  try {
    chrome.runtime.sendMessage({ type: "UPDATE_BADGE", count });
  } catch (_err) {}
}

function renderDesktopRules(bypassKey, blockedSites) {
  const keyText = String(bypassKey || "Alt").toLowerCase() === "none"
    ? "已禁用"
    : `${bypassKey} + 点击`;
  const count = Array.isArray(blockedSites) ? blockedSites.length : 0;
  desktopRulesBox.textContent = `桌面端规则已同步：绕过快捷键【${keyText}】 | 屏蔽网站【${count} 个】`;
}

async function bridgeFetch(path, options = {}, timeoutMs = 2000) {
  const controller = new AbortController();
  const timer = setTimeout(() => controller.abort(), timeoutMs);
  try {
    const headers = Object.assign({}, options.headers || {});
    if (state.token) headers["X-FastDM-Token"] = state.token;
    const resp = await fetch(`http://127.0.0.1:${state.port}${path}`, {
      ...options,
      headers,
      signal: controller.signal
    });
    let data = null;
    try {
      data = await resp.json();
    } catch (_err) {
      data = null;
    }
    return { status: resp.status, ok: resp.ok, data };
  } finally {
    clearTimeout(timer);
  }
}

function renderHeaderStatus() {
  const inProgressCount = (state.summary.active || 0) + (state.summary.queued || 0);
  tasksCountPill.textContent = String(state.summary.totalCount || 0);
  newDownloadBtn.disabled = !state.connected;
  openMainBtn.disabled = !state.connected;

  if (!state.connected) {
    connDot.className = "dot err";
    connSummary.textContent = state.authError
      ? "Token 校验失败，请在设置中核对"
      : `未连接 FastDM (127.0.0.1:${state.port})`;
    return;
  }

  if (inProgressCount > 0) {
    connDot.className = "dot busy";
    const speedPart = state.summary.totalSpeedBytesPerSec > 0
      ? ` | ${formatBytes(state.summary.totalSpeedBytesPerSec)}/s`
      : "";
    connSummary.textContent = `已连接 | ${inProgressCount} 个进行中${speedPart}`;
  } else {
    connDot.className = "dot ok";
    connSummary.textContent = `已连接 FastDM (端口 ${state.port}) | 空闲就绪`;
  }
}

function renderFilterCountsAndBatchButtons() {
  const activeTotal = (state.summary.active || 0) + (state.summary.queued || 0);
  cntAll.textContent = String(state.summary.totalCount || 0);
  cntActive.textContent = String(activeTotal);
  cntCompleted.textContent = String(state.summary.completed || 0);
  cntPaused.textContent = String(state.summary.pausedOrError || 0);

  pauseAllBtn.style.display = state.connected && activeTotal > 0 ? "" : "none";
  resumeAllBtn.style.display = state.connected && (state.summary.pausedOrError || 0) > 0 ? "" : "none";
  clearCompletedBtn.style.display = state.connected && (state.summary.completed || 0) > 0 ? "" : "none";
}

function getFilteredTasks() {
  const q = state.search.trim().toLowerCase();
  return state.tasks.filter((task) => {
    if (state.filter === "active" && !ACTIVE_STATUSES.has(task.status)) return false;
    if (state.filter === "completed" && task.status !== "Completed") return false;
    if (state.filter === "paused" && !PAUSED_STATUSES.has(task.status)) return false;

    if (q) {
      const name = String(task.fileName || "").toLowerCase();
      const url = String(task.url || "").toLowerCase();
      if (!name.includes(q) && !url.includes(q)) return false;
    }
    return true;
  });
}

function createButton(label, className, onClick, options = {}) {
  const btn = document.createElement("button");
  btn.type = "button";
  btn.className = className;
  btn.textContent = label;
  if (options.title) btn.title = options.title;
  if (options.disabled) btn.disabled = true;
  btn.addEventListener("click", onClick);
  return btn;
}

function buildTaskCard(task) {
  const card = document.createElement("div");
  card.className = "task-card";
  const statusClass = getStatusClass(task.status);
  const isBusy = state.busyTaskIds.has(task.id);

  // Header
  const head = document.createElement("div");
  head.className = "task-head";

  const titleWrap = document.createElement("div");
  titleWrap.className = "task-title-wrap";

  const iconKey = getIconCacheKey(task);
  const iconSlot = document.createElement("span");
  iconSlot.className = "file-icon-slot";
  iconSlot.dataset.iconKey = iconKey;
  const cachedIconUrl = iconUrlCache.get(iconKey);
  if (cachedIconUrl && cachedIconUrl !== "pending" && cachedIconUrl !== "failed") {
    const img = document.createElement("img");
    img.className = "file-icon-img";
    img.src = cachedIconUrl;
    img.alt = "";
    iconSlot.appendChild(img);
  } else {
    const extTag = document.createElement("span");
    extTag.className = "ext-tag mono";
    extTag.textContent = getFileTypeTag(task.fileName);
    iconSlot.appendChild(extTag);
    if (state.connected) ensureTaskIconLoaded(task, iconKey);
  }

  const nameEl = document.createElement("span");
  nameEl.className = "task-name";
  nameEl.textContent = task.fileName || "未命名文件";
  const host = getHostFromUrl(task.url);
  nameEl.title = host ? `${task.fileName}\n${task.url}` : String(task.fileName || "");

  titleWrap.appendChild(iconSlot);
  titleWrap.appendChild(nameEl);

  const badge = document.createElement("span");
  badge.className = `status-badge ${statusClass}`;
  badge.textContent = task.status === "Error" ? "下载失败" : (task.statusText || task.status);
  if (task.statusMessage) badge.title = task.statusMessage;

  head.appendChild(titleWrap);
  head.appendChild(badge);
  card.appendChild(head);

  // Progress bar (IDM 风格实心硬边条 + 居中百分比)
  const track = document.createElement("div");
  track.className = `progress-track ${task.status === "Completed" ? "completed" : ""}`;
  const fill = document.createElement("div");
  fill.className = `progress-fill ${statusClass}`;
  const hasKnownSize = Number(task.totalSize) > 0;
  const pct = Math.max(0, Math.min(100, Number(task.progress) || 0));
  if (!hasKnownSize && (task.status === "Downloading" || task.status === "Connecting" || task.status === "Reconnecting")) {
    fill.classList.add("indeterminate");
  } else {
    fill.style.width = `${task.status === "Completed" ? 100 : pct}%`;
  }
  const pctLabel = document.createElement("div");
  pctLabel.className = "progress-label mono";
  pctLabel.textContent = task.status === "Completed"
    ? "100%"
    : (hasKnownSize ? `${pct.toFixed(1)}%` : formatBytes(task.downloadedBytes));
  track.appendChild(fill);
  track.appendChild(pctLabel);
  card.appendChild(track);

  // Meta row
  const meta = document.createElement("div");
  meta.className = "task-meta mono";
  const metaLeft = document.createElement("span");
  metaLeft.className = "meta-left";
  const metaRight = document.createElement("span");
  metaRight.className = "meta-right";

  if (task.status === "Completed") {
    const sizeText = hasKnownSize ? formatBytes(task.totalSize) : formatBytes(task.downloadedBytes);
    if (task.fileExists === false) {
      metaLeft.textContent = `${sizeText} | 文件已移动或删除`;
      metaLeft.classList.add("missing-file");
    } else {
      metaLeft.textContent = host ? `${sizeText} | ${host}` : sizeText;
    }

    const parts = [];
    const dur = formatDuration(task.completedDurationSeconds);
    if (dur) parts.push(`耗时 ${dur}`);
    if (Number(task.completedAverageSpeedBytesPerSec) > 0) {
      parts.push(`均速 ${formatBytes(task.completedAverageSpeedBytesPerSec)}/s`);
    }
    metaRight.textContent = parts.length > 0 ? parts.join(" | ") : "100%";
  } else if (ACTIVE_STATUSES.has(task.status)) {
    metaLeft.textContent = hasKnownSize
      ? `${formatBytes(task.downloadedBytes)} / ${formatBytes(task.totalSize)} (${pct.toFixed(1)}%)`
      : formatBytes(task.downloadedBytes);

    const rightParts = [];
    if (Number(task.speedBytesPerSec) > 0) {
      rightParts.push(`${formatBytes(task.speedBytesPerSec)}/s`);
    }
    const eta = formatEta(task.etaSeconds);
    if (eta) rightParts.push(eta);
    if (rightParts.length === 0) {
      rightParts.push(task.status === "Queued" ? "等待队列" : "连接中...");
    }
    metaRight.textContent = rightParts.join(" | ");
  } else {
    metaLeft.textContent = hasKnownSize
      ? `${formatBytes(task.downloadedBytes)} / ${formatBytes(task.totalSize)} (${pct.toFixed(1)}%)`
      : formatBytes(task.downloadedBytes);

    if (task.status === "Error") {
      metaRight.textContent = task.statusMessage || "下载失败";
      metaRight.title = task.statusMessage || "下载失败";
      metaRight.classList.add("error-text");
    } else {
      metaRight.textContent = host || "已暂停";
    }
  }

  meta.appendChild(metaLeft);
  meta.appendChild(metaRight);
  card.appendChild(meta);

  // Actions row
  const actions = document.createElement("div");
  actions.className = "task-actions";

  if (state.pendingDeleteTaskId === task.id) {
    const confirmWrap = document.createElement("div");
    confirmWrap.className = "delete-confirm";

    const label = document.createElement("span");
    label.className = "delete-confirm-label";
    label.textContent = "确认删除此任务？";

    const btns = document.createElement("div");
    btns.className = "delete-confirm-btns";
    btns.appendChild(createButton("仅删记录", "act-btn", () => {
      state.pendingDeleteTaskId = null;
      void runTaskAction("delete", task.id, { deleteFiles: false, successToast: "已移除任务记录" });
    }, { disabled: isBusy }));
    btns.appendChild(createButton("同时删文件", "act-btn danger", () => {
      state.pendingDeleteTaskId = null;
      void runTaskAction("delete", task.id, { deleteFiles: true, successToast: "已删除任务及本地文件" });
    }, { disabled: isBusy }));
    btns.appendChild(createButton("取消", "act-btn", () => {
      state.pendingDeleteTaskId = null;
      renderTaskList();
    }));

    confirmWrap.appendChild(label);
    confirmWrap.appendChild(btns);
    actions.appendChild(confirmWrap);
  } else if (task.status === "Completed") {
    actions.appendChild(createButton("打开文件", "act-btn primary", () => {
      void runTaskAction("open_file", task.id);
    }, {
      disabled: isBusy || task.fileExists === false,
      title: task.fileExists === false ? "文件不存在或已被移动" : "使用系统默认程序打开文件"
    }));
    actions.appendChild(createButton("打开目录", "act-btn", () => {
      void runTaskAction("open_folder", task.id);
    }, { disabled: isBusy }));
    actions.appendChild(createButton("重新下载", "act-btn", () => {
      void runTaskAction("restart", task.id, { successToast: "已开始重新下载" });
    }, { disabled: isBusy }));
    actions.appendChild(createButton("删除", "act-btn danger", () => {
      state.pendingDeleteTaskId = task.id;
      renderTaskList();
    }, { disabled: isBusy }));
  } else if (ACTIVE_STATUSES.has(task.status)) {
    actions.appendChild(createButton("暂停", "act-btn", () => {
      void runTaskAction("pause", task.id, { successToast: "任务已暂停" });
    }, { disabled: isBusy }));
    actions.appendChild(createButton("进度窗", "act-btn primary", () => {
      void runTaskAction("show_popup", task.id);
    }, { disabled: isBusy, title: "在桌面显示独立进度窗口" }));
    actions.appendChild(createButton("删除", "act-btn danger", () => {
      state.pendingDeleteTaskId = task.id;
      renderTaskList();
    }, { disabled: isBusy }));
  } else {
    actions.appendChild(createButton(task.status === "Error" ? "重试" : "继续", "act-btn primary", () => {
      void runTaskAction("resume", task.id, { successToast: "任务已继续" });
    }, { disabled: isBusy }));
    actions.appendChild(createButton("重下", "act-btn", () => {
      void runTaskAction("restart", task.id, { successToast: "已开始重新下载" });
    }, { disabled: isBusy }));
    actions.appendChild(createButton("进度窗", "act-btn", () => {
      void runTaskAction("show_popup", task.id);
    }, { disabled: isBusy, title: "在桌面显示独立进度窗口" }));
    actions.appendChild(createButton("删除", "act-btn danger", () => {
      state.pendingDeleteTaskId = task.id;
      renderTaskList();
    }, { disabled: isBusy }));
  }

  card.appendChild(actions);
  return card;
}

function renderEmptyState(title, desc, buttons = []) {
  const wrap = document.createElement("div");
  wrap.className = "empty-state";

  const t = document.createElement("div");
  t.className = "empty-title";
  t.textContent = title;
  wrap.appendChild(t);

  const d = document.createElement("div");
  d.className = "empty-desc";
  d.textContent = desc;
  wrap.appendChild(d);

  if (buttons.length > 0) {
    const actWrap = document.createElement("div");
    actWrap.className = "empty-actions";
    for (const b of buttons) actWrap.appendChild(b);
    wrap.appendChild(actWrap);
  }

  taskListEl.replaceChildren(wrap);
}

function renderTaskList() {
  const prevScrollTop = taskListEl.scrollTop;

  if (!state.connected) {
    const title = state.authError ? "配对 Token 校验失败" : "尚未连接到 FastDM 桌面端";
    const desc = state.authError
      ? "请打开「接管设置」，核对配对 Token 是否与桌面端 FastDM 设置一致。"
      : `请先启动 FastDM，并确认本地接管服务监听端口 ${state.port} 已开启。`;
    renderEmptyState(title, desc, [
      createButton("重新连接", "btn btn-primary", () => void fetchTasks(true)),
      createButton("接管设置", "btn btn-ghost", () => switchTab("settings"))
    ]);
    return;
  }

  if (state.tasks.length === 0) {
    renderEmptyState(
      "暂无下载任务",
      "在浏览器中点击下载链接时会自动交由 FastDM 接管，也可以点击下方按钮手动新建任务。",
      [createButton("+ 新建下载", "btn btn-primary", () => void runGlobalAction("new_download"))]
    );
    return;
  }

  const filtered = getFilteredTasks();
  if (filtered.length === 0) {
    renderEmptyState(
      "没有匹配的下载任务",
      "当前筛选条件或搜索关键词下暂无结果。",
      [createButton("显示全部任务", "btn btn-ghost", () => {
        state.filter = "all";
        state.search = "";
        searchInput.value = "";
        updateFilterChipsUi();
        renderTaskList();
      })]
    );
    return;
  }

  // 若确认删除的目标任务已不存在则自动清除状态
  if (state.pendingDeleteTaskId && !state.tasks.some((t) => t.id === state.pendingDeleteTaskId)) {
    state.pendingDeleteTaskId = null;
  }

  const frag = document.createDocumentFragment();
  for (const task of filtered) {
    frag.appendChild(buildTaskCard(task));
  }
  taskListEl.replaceChildren(frag);
  taskListEl.scrollTop = prevScrollTop;
}

function updateFilterChipsUi() {
  for (const chip of filterChips) {
    chip.classList.toggle("active", chip.dataset.filter === state.filter);
  }
}

async function fetchTasks(showManualFeedback = false) {
  if (state.isFetchingTasks) return;
  state.isFetchingTasks = true;
  try {
    const res = await bridgeFetch("/api/tasks", {}, 1800);
    if (res.status === 401) {
      state.connected = false;
      state.authError = true;
      state.connectionError = "Token 不匹配";
      notifyBadge(0);
    } else if (res.ok && res.data && res.data.ok) {
      state.connected = true;
      state.authError = false;
      state.connectionError = "";
      state.tasks = Array.isArray(res.data.tasks) ? res.data.tasks : [];
      state.summary = {
        active: Number(res.data.active) || 0,
        queued: Number(res.data.queued) || 0,
        completed: Number(res.data.completed) || 0,
        pausedOrError: Number(res.data.pausedOrError) || 0,
        totalCount: Number(res.data.totalCount) || state.tasks.length,
        totalSpeedBytesPerSec: Number(res.data.totalSpeedBytesPerSec) || 0
      };
      notifyBadge(state.summary.active + state.summary.queued);
      if (showManualFeedback) showToast("已连接到 FastDM");
    } else {
      state.connected = false;
      state.authError = false;
      state.connectionError = `HTTP ${res.status}`;
      notifyBadge(0);
    }
  } catch (_err) {
    state.connected = false;
    state.authError = false;
    state.connectionError = "未连接到 FastDM";
    notifyBadge(0);
    if (showManualFeedback) showToast("无法连接到 FastDM，请确认软件已启动");
  } finally {
    state.isFetchingTasks = false;
    renderHeaderStatus();
    renderFilterCountsAndBatchButtons();
    renderTaskList();
    scheduleNextPoll();
  }
}

function stopPolling() {
  if (state.pollingTimer) {
    clearTimeout(state.pollingTimer);
    state.pollingTimer = null;
  }
}

function scheduleNextPoll() {
  stopPolling();
  if (state.activeTab !== "tasks") return;
  const delay = state.connected ? 1000 : 3000;
  state.pollingTimer = setTimeout(() => {
    void fetchTasks(false);
  }, delay);
}

async function runTaskAction(action, taskId, options = {}) {
  state.busyTaskIds.add(taskId);
  renderTaskList();
  try {
    const res = await bridgeFetch("/api/tasks/action", {
      method: "POST",
      headers: { "Content-Type": "application/json" },
      body: JSON.stringify({
        action,
        taskId,
        deleteFiles: Boolean(options.deleteFiles)
      })
    }, 4000);

    if (res.ok && res.data && res.data.ok) {
      if (options.successToast) showToast(options.successToast);
      if (state.closeAfterOpen && (action === "open_file" || action === "open_folder")) {
        window.close();
        return;
      }
    } else {
      const msg = (res.data && res.data.error) || `操作失败 (HTTP ${res.status})`;
      showToast(msg);
    }
  } catch (_err) {
    showToast("操作失败：未连接到 FastDM");
  } finally {
    state.busyTaskIds.delete(taskId);
    await fetchTasks(false);
  }
}

async function runGlobalAction(action, successToast = "") {
  try {
    const res = await bridgeFetch("/api/tasks/action", {
      method: "POST",
      headers: { "Content-Type": "application/json" },
      body: JSON.stringify({ action })
    }, 3000);

    if (res.ok && res.data && res.data.ok) {
      if (successToast) showToast(successToast);
      if (action === "open_main" || action === "new_download") {
        window.close();
        return;
      }
      await fetchTasks(false);
    } else {
      const msg = (res.data && res.data.error) || `操作失败 (HTTP ${res.status})`;
      showToast(msg);
    }
  } catch (_err) {
    showToast("操作失败：未连接到 FastDM");
  }
}

async function checkConnection(port, token) {
  state.port = port;
  state.token = token;
  statusBox.className = "status-banner";
  statusBox.textContent = "正在检测 FastDM 连接...";
  try {
    const res = await bridgeFetch("/api/ping", {}, 1500);
    if (res.status === 401) throw new Error("Token 不匹配");
    if (!res.ok) throw new Error("HTTP " + res.status);
    const data = res.data;
    if (data && data.ok) {
      const active = Number(data.active) || 0;
      const queued = Number(data.queued) || 0;
      const stateText = active > 0 ? `正在下载 ${active} 个任务` : "空闲就绪";
      statusBox.className = "status-banner ok";
      statusBox.textContent = `已连接 FastDM（端口 ${port}，${stateText}）`;
      notifyBadge(active + queued);
      if (data.config) {
        const blockedSites = Array.isArray(data.config.blockedSites) ? data.config.blockedSites : [];
        const bypassKey = String(data.config.bypassKey || "Alt");
        await chrome.storage.local.set({
          desktopBlockedSites: blockedSites,
          desktopBypassKey: bypassKey
        });
        renderDesktopRules(bypassKey, blockedSites);
      }
      return;
    }
    throw new Error("无效响应");
  } catch (err) {
    statusBox.className = "status-banner err";
    statusBox.textContent =
      err && err.message === "Token 不匹配"
        ? "配对 Token 校验失败，请检查与 FastDM 设置是否一致"
        : `未连接到 FastDM（127.0.0.1:${port}），请先启动软件`;
  }
}

function switchTab(tab) {
  state.activeTab = tab;
  const isTasks = tab === "tasks";
  tabTasksBtn.classList.toggle("active", isTasks);
  tabSettingsBtn.classList.toggle("active", !isTasks);
  tasksPanel.classList.toggle("active", isTasks);
  settingsPanel.classList.toggle("active", !isTasks);

  if (isTasks) {
    void fetchTasks(false);
  } else {
    stopPolling();
    void checkConnection(Number(portEl.value) || DEFAULT_SETTINGS.bridgePort, tokenEl.value.trim());
  }
}

tabTasksBtn.addEventListener("click", () => switchTab("tasks"));
tabSettingsBtn.addEventListener("click", () => switchTab("settings"));

newDownloadBtn.addEventListener("click", () => void runGlobalAction("new_download"));
openMainBtn.addEventListener("click", () => void runGlobalAction("open_main"));
themeToggleBtn.addEventListener("click", async () => {
  state.darkMode = !state.darkMode;
  applyThemeUi();
  await chrome.storage.local.set({ darkMode: state.darkMode });
});

pauseAllBtn.addEventListener("click", () => void runGlobalAction("pause_all", "已暂停所有下载任务"));
resumeAllBtn.addEventListener("click", () => void runGlobalAction("resume_all", "已继续所有暂停/失败任务"));
clearCompletedBtn.addEventListener("click", () => void runGlobalAction("clear_completed", "已清理所有已完成记录"));

searchInput.addEventListener("input", () => {
  state.search = searchInput.value;
  renderTaskList();
});

for (const chip of filterChips) {
  chip.addEventListener("click", () => {
    state.filter = chip.dataset.filter || "all";
    updateFilterChipsUi();
    renderTaskList();
  });
}

saveBtn.addEventListener("click", async () => {
  const bridgePort = Math.min(65535, Math.max(1, Number(portEl.value) || 16888));
  const bridgeToken = tokenEl.value.trim();
  const minSizeMb = Math.max(0, Number(minSizeEl.value) || 0);
  const showBadge = showBadgeEl.checked;
  const closeAfterOpen = closeAfterOpenEl.checked;
  portEl.value = String(bridgePort);
  minSizeEl.value = String(minSizeMb);

  state.port = bridgePort;
  state.token = bridgeToken;
  state.showBadge = showBadge;
  state.closeAfterOpen = closeAfterOpen;

  await chrome.storage.local.set({
    enabled: enabledEl.checked,
    showBadge,
    closeAfterOpen,
    bridgePort,
    bridgeToken,
    minSizeMb,
    extWhitelist: extWhiteEl.value.trim(),
    extBlacklist: extBlackEl.value.trim(),
    siteWhitelist: siteWhiteEl.value.trim()
  });

  if (!showBadge) notifyBadge(0);
  await checkConnection(bridgePort, bridgeToken);
  showToast("设置已保存");
});

pingBtn.addEventListener("click", async () => {
  await checkConnection(Number(portEl.value) || 16888, tokenEl.value.trim());
});

window.addEventListener("unload", () => {
  stopPolling();
  for (const val of iconUrlCache.values()) {
    if (typeof val === "string" && val.startsWith("blob:")) {
      URL.revokeObjectURL(val);
    }
  }
});

async function init() {
  const stored = await chrome.storage.local.get(DEFAULT_SETTINGS);
  state.port = Number(stored.bridgePort) || DEFAULT_SETTINGS.bridgePort;
  state.token = String(stored.bridgeToken || "").trim();
  state.showBadge = stored.showBadge !== false;
  state.closeAfterOpen = stored.closeAfterOpen !== false;
  state.darkMode = Boolean(stored.darkMode);
  applyThemeUi();

  enabledEl.checked = Boolean(stored.enabled);
  showBadgeEl.checked = state.showBadge;
  closeAfterOpenEl.checked = state.closeAfterOpen;
  portEl.value = String(state.port);
  tokenEl.value = state.token;
  minSizeEl.value = String(stored.minSizeMb || 0);
  extWhiteEl.value = String(stored.extWhitelist || "");
  extBlackEl.value = String(stored.extBlacklist || "");
  siteWhiteEl.value = String(stored.siteWhitelist || "");
  renderDesktopRules(stored.desktopBypassKey, stored.desktopBlockedSites);

  // 启动时加载下载列表，同时异步同步一次桌面端屏蔽规则
  await fetchTasks(false);
  void chrome.runtime.sendMessage({ type: "SYNC_DESKTOP_CONFIG" }, (res) => {
    if (chrome.runtime.lastError) return;
    if (res && res.ok && res.config) {
      renderDesktopRules(res.config.bypassKey, res.config.blockedSites);
    }
  });
}

init();
