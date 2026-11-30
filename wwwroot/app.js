// nccchat Web Frontend (Phase 2) — Strict American English (en-US)
// All untrusted text is rendered strictly via textContent (never innerHTML).

const THEME_STORAGE_KEY = 'nccchat_theme';
const TIMESTAMPS_STORAGE_KEY = 'nccchat_timestamps';
const SOUND_STORAGE_KEY = 'nccchat_sound';
const NICK_STORAGE_KEY = 'nccchat_nick';
const PING_INTERVAL_MS = 25000;
const MAX_TIMELINE_NODES = 600;
const MAX_INPUT_HISTORY = 50;

const state = {
  ws: null,
  connected: false,
  authenticated: false,
  authMode: 'guest',
  self: null,
  prefs: { sayVerb: 'says', whisperVerb: 'whispers' },
  users: new Map(),
  channels: new Map(),
  pingTimer: null,
  showTimestamps: true,
  soundEnabled: false,
  intentionalClose: false,
  unreadCount: 0,
  pendingInvite: null,
  pendingJoinChannel: null,
  selectedUserSlot: null,
  history: [],
  historyIndex: -1,
  historyDraft: '',
  tabCycle: null
};

// DOM elements — Login
const loginView = document.getElementById('login-view');
const chatView = document.getElementById('chat-view');
const serverStatusPill = document.getElementById('server-status-pill');
const authTabButtons = Array.from(document.querySelectorAll('[data-auth-mode]'));
const themeToggleButtons = Array.from(document.querySelectorAll('[data-theme-toggle]'));
const loginForm = document.getElementById('login-form');
const nickInput = document.getElementById('nick-input');
const passwordField = document.getElementById('password-field');
const passwordInput = document.getElementById('password-input');
const httpWarning = document.getElementById('http-warning');
const loginError = document.getElementById('login-error');
const connectBtn = document.getElementById('connect-btn');
const transportsList = document.getElementById('transports-list');

// DOM elements — Chat Header & Banners
const channelsDrawerBtn = document.getElementById('channels-drawer-btn');
const closeChannelsBtn = document.getElementById('close-channels-btn');
const channelSidebar = document.getElementById('channel-sidebar');
const sidebarChannelCount = document.getElementById('sidebar-channel-count');
const createChannelBtn = document.getElementById('create-channel-btn');
const channelGuestHint = document.getElementById('channel-guest-hint');
const channelList = document.getElementById('channel-list');
const sidebarSettingsBtn = document.getElementById('sidebar-settings-btn');

const channelTitle = document.getElementById('channel-title');
const channelLockBadge = document.getElementById('channel-lock-badge');
const opSettingsBtn = document.getElementById('op-settings-btn');
const leaveChannelBtn = document.getElementById('leave-channel-btn');
const selfBadge = document.getElementById('self-badge');
const settingsBtn = document.getElementById('settings-btn');
const usersDrawerBtn = document.getElementById('users-drawer-btn');
const closeUsersBtn = document.getElementById('close-users-btn');
const drawerBackdrop = document.getElementById('drawer-backdrop');
const userSidebar = document.getElementById('user-sidebar');
const mobileUserCount = document.getElementById('mobile-user-count');
const sidebarUserCount = document.getElementById('sidebar-user-count');
const userListContainer = document.getElementById('user-list-container');
const disconnectBtn = document.getElementById('disconnect-btn');

const connectionBanner = document.getElementById('connection-banner');
const connectionBannerText = document.getElementById('connection-banner-text');
const reconnectBtn = document.getElementById('reconnect-btn');

const inviteBanner = document.getElementById('invite-banner');
const inviteBannerText = document.getElementById('invite-banner-text');
const inviteJoinBtn = document.getElementById('invite-join-btn');
const inviteDismissBtn = document.getElementById('invite-dismiss-btn');

const timeline = document.getElementById('timeline');
const scrollBottomBtn = document.getElementById('scroll-bottom-btn');
const composer = document.getElementById('composer');
const messageInput = document.getElementById('message-input');
const sendBtn = document.getElementById('send-btn');

// DOM elements — Modals
const createChannelModal = document.getElementById('create-channel-modal');
const createChannelForm = document.getElementById('create-channel-form');
const newChannelNameInput = document.getElementById('new-channel-name');
const createChannelError = document.getElementById('create-channel-error');

const joinPasswordModal = document.getElementById('join-password-modal');
const joinPasswordForm = document.getElementById('join-password-form');
const joinPasswordPrompt = document.getElementById('join-password-prompt');
const joinChannelPasswordInput = document.getElementById('join-channel-password');
const joinPasswordError = document.getElementById('join-password-error');

const opSettingsModal = document.getElementById('op-settings-modal');
const opSettingsChannel = document.getElementById('op-settings-channel');
const opPasswordForm = document.getElementById('op-password-form');
const opNewPasswordInput = document.getElementById('op-new-password');
const opRemovePasswordBtn = document.getElementById('op-remove-password-btn');

const settingsModal = document.getElementById('settings-modal');
const settingsSessionSummary = document.getElementById('settings-session-summary');
const settingsGuestControls = document.getElementById('settings-guest-controls');
const settingsNickForm = document.getElementById('settings-nick-form');
const settingsNickInput = document.getElementById('settings-nick-input');
const settingsAccountPasswordInput = document.getElementById('settings-account-password');
const settingsLoginBtn = document.getElementById('settings-login-btn');
const settingsRegisterBtn = document.getElementById('settings-register-btn');
const settingsAdminControls = document.getElementById('settings-admin-controls');
const settingsGrantAdminForm = document.getElementById('settings-grant-admin-form');
const settingsAdminUsernameInput = document.getElementById('settings-admin-username');
const settingsVerbsForm = document.getElementById('settings-verbs-form');
const settingsSayVerbInput = document.getElementById('settings-say-verb');
const settingsWhisperVerbInput = document.getElementById('settings-whisper-verb');
const settingsTimestampsToggle = document.getElementById('settings-timestamps-toggle');
const settingsSoundToggle = document.getElementById('settings-sound-toggle');
const settingsFeedback = document.getElementById('settings-feedback');

const userActionModal = document.getElementById('user-action-modal');
const userActionHeading = document.getElementById('user-action-heading');
const userActionMeta = document.getElementById('user-action-meta');
const userActionButtons = document.getElementById('user-action-buttons');

let audioContext = null;

// --- Theme Management (Dark / Light) ---

function getInitialTheme() {
  try {
    const saved = localStorage.getItem(THEME_STORAGE_KEY);
    if (saved === 'dark' || saved === 'light') {
      return saved;
    }
  } catch {
    // Ignore storage errors
  }

  if (window.matchMedia && window.matchMedia('(prefers-color-scheme: light)').matches) {
    return 'light';
  }
  return 'dark';
}

function applyTheme(theme) {
  const normalized = theme === 'light' ? 'light' : 'dark';
  document.documentElement.dataset.theme = normalized;
  const buttonLabel = normalized === 'dark' ? 'Light Mode' : 'Dark Mode';
  const ariaLabel = normalized === 'dark' ? 'Switch to light mode' : 'Switch to dark mode';

  for (const btn of themeToggleButtons) {
    btn.textContent = buttonLabel;
    btn.setAttribute('aria-label', ariaLabel);
  }

  try {
    localStorage.setItem(THEME_STORAGE_KEY, normalized);
  } catch {
    // Ignore storage errors
  }
}

function toggleTheme() {
  const current = document.documentElement.dataset.theme === 'light' ? 'light' : 'dark';
  applyTheme(current === 'dark' ? 'light' : 'dark');
}

// --- Preferences (Timestamps & Sound) ---

function loadBoolPref(key, fallback) {
  try {
    const raw = localStorage.getItem(key);
    if (raw === 'true') return true;
    if (raw === 'false') return false;
  } catch {
    // Ignore storage errors
  }
  return fallback;
}

function setShowTimestamps(enabled) {
  state.showTimestamps = Boolean(enabled);
  settingsTimestampsToggle.checked = state.showTimestamps;

  for (const timeEl of timeline.querySelectorAll('.msg-time')) {
    timeEl.hidden = !state.showTimestamps;
  }

  try {
    localStorage.setItem(TIMESTAMPS_STORAGE_KEY, String(state.showTimestamps));
  } catch {
    // Ignore storage errors
  }
}

function setSoundEnabled(enabled) {
  state.soundEnabled = Boolean(enabled);
  settingsSoundToggle.checked = state.soundEnabled;

  try {
    localStorage.setItem(SOUND_STORAGE_KEY, String(state.soundEnabled));
  } catch {
    // Ignore storage errors
  }
}

function playNotificationBeep() {
  if (!state.soundEnabled) {
    return;
  }

  try {
    const AudioCtx = window.AudioContext || window.webkitAudioContext;
    if (!AudioCtx) {
      return;
    }
    if (!audioContext) {
      audioContext = new AudioCtx();
    }
    if (audioContext.state === 'suspended') {
      audioContext.resume().catch(() => {});
    }
    const osc = audioContext.createOscillator();
    const gain = audioContext.createGain();
    osc.type = 'sine';
    osc.frequency.setValueAtTime(880, audioContext.currentTime);
    gain.gain.setValueAtTime(0.05, audioContext.currentTime);
    gain.gain.exponentialRampToValueAtTime(0.001, audioContext.currentTime + 0.09);
    osc.connect(gain);
    gain.connect(audioContext.destination);
    osc.start();
    osc.stop(audioContext.currentTime + 0.095);
  } catch {
    // Ignore audio errors when autoplay is blocked
  }
}

function updateDocumentTitle() {
  if (!state.authenticated || !state.self) {
    document.title = 'nccchat — Retro Multiuser Chat';
    return;
  }
  const chanDisplay = `#${state.self.channelName || 'Lobby'}`;
  document.title = state.unreadCount > 0
    ? `(${state.unreadCount}) nccchat — ${chanDisplay}`
    : `nccchat — ${chanDisplay}`;
}

function noteIncomingActivity(isWhisper, text) {
  if (document.hidden) {
    state.unreadCount += 1;
    updateDocumentTitle();
  }

  if (isWhisper) {
    playNotificationBeep();
    return;
  }

  if (state.self && state.self.nick && typeof text === 'string') {
    const lowerText = text.toLowerCase();
    const lowerNick = state.self.nick.toLowerCase();
    if (lowerText.includes(lowerNick)) {
      playNotificationBeep();
    }
  }
}

// --- Passive Server Info (/api/info) ---

async function loadServerInfo() {
  try {
    const res = await fetch('/api/info', { cache: 'no-store' });
    if (!res.ok) {
      throw new Error('Server unavailable');
    }

    const info = await res.json();
    const userLabel = info.onlineUsers === 1 ? '1 user online' : `${info.onlineUsers} users online`;
    const chanLabel = info.activeChannels === 1 ? '1 active channel' : `${info.activeChannels} active channels`;
    serverStatusPill.textContent = `${userLabel} · ${chanLabel}`;
    renderTransportsInfo(info.transports, info.publicHost);
  } catch {
    serverStatusPill.textContent = 'Server status unavailable';
  }
}

function renderTransportsInfo(transports, publicHost) {
  transportsList.replaceChildren();
  if (!transports) {
    return;
  }

  const host = publicHost || window.location.hostname || 'localhost';
  const rows = [];
  if (transports.telnetPort > 0) rows.push(['Telnet', `${host}:${transports.telnetPort}`]);
  if (transports.sshPort > 0) rows.push(['SSH', `ssh <nick>@${host} -p ${transports.sshPort}`]);
  if (transports.ircPort > 0) rows.push(['IRC (plain)', `${host}:${transports.ircPort}`]);
  if (transports.ircTlsPort > 0) rows.push(['IRC (TLS)', `${host}:+${transports.ircTlsPort}`]);

  for (const [label, value] of rows) {
    const dt = document.createElement('dt');
    dt.textContent = label;
    const dd = document.createElement('dd');
    dd.textContent = value;
    transportsList.append(dt, dd);
  }
}

// --- Auth Form Helpers ---

function setAuthMode(mode) {
  state.authMode = mode;
  for (const btn of authTabButtons) {
    const isActive = btn.dataset.authMode === mode;
    btn.classList.toggle('active', isActive);
    btn.setAttribute('aria-selected', String(isActive));
  }

  const needsPassword = mode === 'login' || mode === 'register';
  passwordField.hidden = !needsPassword;
  passwordInput.required = needsPassword;
  passwordInput.setAttribute('autocomplete', mode === 'register' ? 'new-password' : 'current-password');
  httpWarning.hidden = !(needsPassword && window.location.protocol === 'http:');

  if (mode === 'guest') {
    connectBtn.textContent = 'Enter Chat as Guest';
  } else if (mode === 'login') {
    connectBtn.textContent = 'Log In & Enter Chat';
  } else {
    connectBtn.textContent = 'Register & Enter Chat';
  }

  hideLoginError();
}

function showLoginError(message) {
  loginError.textContent = message;
  loginError.hidden = false;
}

function hideLoginError() {
  loginError.textContent = '';
  loginError.hidden = true;
}

function setConnectBusy(busy) {
  connectBtn.disabled = busy;
  nickInput.disabled = busy;
  passwordInput.disabled = busy;
}

// --- WebSocket Connection ---

function buildWebSocketUrl() {
  const proto = window.location.protocol === 'https:' ? 'wss:' : 'ws:';
  return `${proto}//${window.location.host}/ws`;
}

function sendJson(payload) {
  if (!state.ws || state.ws.readyState !== WebSocket.OPEN) {
    return false;
  }
  state.ws.send(JSON.stringify(payload));
  return true;
}

function startPingTimer() {
  stopPingTimer();
  state.pingTimer = window.setInterval(() => {
    sendJson({ type: 'ping', id: Date.now() });
  }, PING_INTERVAL_MS);
}

function stopPingTimer() {
  if (state.pingTimer !== null) {
    window.clearInterval(state.pingTimer);
    state.pingTimer = null;
  }
}

function connectAndAuth(nick, mode, password) {
  hideLoginError();
  setConnectBusy(true);

  if (state.ws && state.ws.readyState === WebSocket.OPEN && !state.authenticated) {
    sendJson({
      type: 'auth',
      nick,
      mode,
      password: mode === 'guest' ? undefined : password
    });
    return;
  }

  closeExistingSocket(false);
  state.intentionalClose = false;

  const ws = new WebSocket(buildWebSocketUrl());
  state.ws = ws;

  ws.addEventListener('open', () => {
    state.connected = true;
    startPingTimer();
    sendJson({
      type: 'auth',
      nick,
      mode,
      password: mode === 'guest' ? undefined : password
    });
  });

  ws.addEventListener('message', (event) => {
    if (typeof event.data !== 'string') {
      return;
    }

    let msg;
    try {
      msg = JSON.parse(event.data);
    } catch {
      return;
    }

    handleServerEvent(msg);
  });

  ws.addEventListener('close', (event) => {
    stopPingTimer();
    const wasAuthenticated = state.authenticated;
    state.connected = false;
    state.authenticated = false;
    state.ws = null;
    setConnectBusy(false);

    if (state.intentionalClose) {
      return;
    }

    const reasonText = describeCloseEvent(event);
    if (!wasAuthenticated) {
      if (loginError.hidden) {
        showLoginError(reasonText);
      }
    } else {
      closeAllModals();
      showDisconnectedBanner(reasonText);
      appendSystemLine(reasonText, 'error', new Date().toISOString());
    }
  });

  ws.addEventListener('error', () => {
    if (!state.authenticated && loginError.hidden) {
      showLoginError('Unable to reach the chat server. Please try again.');
    }
  });
}

function closeExistingSocket(intentional) {
  stopPingTimer();
  state.intentionalClose = intentional;
  if (state.ws) {
    try {
      state.ws.close(1000, 'Client disconnect');
    } catch {
      // Ignore close error
    }
    state.ws = null;
  }
  state.connected = false;
  state.authenticated = false;
}

function describeCloseEvent(event) {
  switch (event.code) {
    case 4001:
      return 'You are already connected from this IP address. Only one connection per IP is allowed.';
    case 4002:
      return 'Server is full. Please check back later.';
    case 4003:
      return 'Too many pending connections. Please try again in a moment.';
    case 4004:
      return 'Authentication timed out. Please try again.';
    case 4005:
      return 'Disconnected due to inactivity.';
    case 4006:
      return 'Disconnected due to message flood limit.';
    case 4007:
      return 'You were disconnected by an administrator.';
    case 4008:
      return 'Disconnected due to a protocol error.';
    case 4009:
      return 'The server is shutting down.';
    default:
      return event.reason || 'Connection to the chat server closed.';
  }
}

// --- Channel State Synchronization ---

function syncChannelCountsAndPrune() {
  if (!state.channels.has(0)) {
    state.channels.set(0, { number: 0, name: 'Lobby', userCount: 0, hasPassword: false });
  }

  const counts = new Map();
  counts.set(0, 0);

  for (const user of state.users.values()) {
    const chNo = user.channelNumber || 0;
    counts.set(chNo, (counts.get(chNo) || 0) + 1);
    if (!state.channels.has(chNo)) {
      state.channels.set(chNo, {
        number: chNo,
        name: chNo === 0 ? 'Lobby' : (user.channelName || `Channel${chNo}`),
        userCount: 0,
        hasPassword: false
      });
    }
  }

  for (const [chNo, ch] of Array.from(state.channels.entries())) {
    const count = counts.get(chNo) || 0;
    if (chNo > 0 && count === 0) {
      state.channels.delete(chNo);
    } else {
      ch.userCount = count;
    }
  }
}

// --- Server Event Handlers ---

function handleServerEvent(msg) {
  if (!msg || typeof msg.type !== 'string') {
    return;
  }

  switch (msg.type) {
    case 'auth_error':
      setConnectBusy(false);
      showLoginError(msg.message || 'Authentication failed.');
      return;

    case 'welcome':
      onWelcome(msg);
      return;

    case 'state_snapshot':
      applyStateSnapshot(msg);
      return;

    case 'message':
      appendChannelMessage(msg);
      if (!msg.self) {
        noteIncomingActivity(false, msg.text);
      }
      return;

    case 'whisper':
      appendWhisperMessage(msg);
      if (msg.direction === 'in') {
        noteIncomingActivity(true, msg.text);
      }
      return;

    case 'user_joined':
      if (msg.user) {
        state.users.set(msg.user.slot, msg.user);
        syncChannelCountsAndPrune();
        renderChannels();
        renderUsers();
        appendSystemLine(`(${msg.user.slot}) ${msg.user.nick} joined the chat.`, 'system', msg.ts);
      }
      return;

    case 'user_left':
      state.users.delete(msg.slot);
      syncChannelCountsAndPrune();
      renderChannels();
      renderUsers();
      appendSystemLine(
        `(${msg.slot}) ${msg.nick} left the chat${msg.reason ? ` (${msg.reason})` : ''}.`,
        'system',
        msg.ts
      );
      return;

    case 'user_dropped':
      state.users.delete(msg.slot);
      syncChannelCountsAndPrune();
      renderChannels();
      renderUsers();
      if (msg.self) {
        appendSystemLine(`You were dropped from the chat by ${msg.adminNick}.`, 'error', msg.ts);
      } else {
        appendSystemLine(`(${msg.slot}) ${msg.nick} was dropped by ${msg.adminNick}.`, 'warn', msg.ts);
      }
      return;

    case 'channel_created':
      if (msg.channel) {
        state.channels.set(msg.channel.number, { ...msg.channel });
      }
      if (msg.creator && state.users.has(msg.creator.slot) && msg.channel) {
        const u = state.users.get(msg.creator.slot);
        u.channelNumber = msg.channel.number;
        u.channelName = msg.channel.name;
        u.isChannelOp = true;
      }
      if (state.self && msg.creator && msg.creator.slot === state.self.slot && msg.channel) {
        state.self.channelNumber = msg.channel.number;
        state.self.channelName = msg.channel.name;
        state.self.isChannelOp = true;
        if (createChannelModal.open) {
          createChannelModal.close();
        }
        updateHeader();
      }
      syncChannelCountsAndPrune();
      renderChannels();
      renderUsers();
      appendSystemLine(
        `${msg.creator.nick} created channel #${msg.channel.name} (${msg.channel.number}).`,
        'system',
        msg.ts
      );
      return;

    case 'user_switched_channel':
      if (state.users.has(msg.slot)) {
        const u = state.users.get(msg.slot);
        u.channelNumber = msg.newChannelNumber;
        u.channelName = msg.newChannelName;
        u.isChannelOp = false;
      }
      if (state.self && msg.slot === state.self.slot) {
        state.self.channelNumber = msg.newChannelNumber;
        state.self.channelName = msg.newChannelName;
        state.self.isChannelOp = false;
        if (joinPasswordModal.open) {
          joinPasswordModal.close();
        }
        if (state.pendingInvite && state.pendingInvite.channelNumber === msg.newChannelNumber) {
          hideInviteBanner();
        }
        updateHeader();
      }
      syncChannelCountsAndPrune();
      renderChannels();
      renderUsers();
      appendSystemLine(
        `(${msg.slot}) ${msg.nick} switched from #${msg.oldChannelName} to #${msg.newChannelName}.`,
        'system',
        msg.ts
      );
      return;

    case 'user_kicked':
      if (msg.target && state.users.has(msg.target.slot)) {
        const u = state.users.get(msg.target.slot);
        u.channelNumber = 0;
        u.channelName = 'Lobby';
        u.isChannelOp = false;
      }
      if (msg.self && state.self) {
        state.self.channelNumber = 0;
        state.self.channelName = 'Lobby';
        state.self.isChannelOp = false;
        updateHeader();
      }
      syncChannelCountsAndPrune();
      renderChannels();
      renderUsers();
      appendSystemLine(
        `${msg.target.nick} was kicked from #${msg.oldChannelName} to #Lobby by ${msg.operator.nick}.`,
        'warn',
        msg.ts
      );
      return;

    case 'channel_op_changed':
      if (msg.previousOpSlot && state.users.has(msg.previousOpSlot)) {
        state.users.get(msg.previousOpSlot).isChannelOp = false;
      }
      if (msg.newOpSlot && state.users.has(msg.newOpSlot)) {
        state.users.get(msg.newOpSlot).isChannelOp = true;
      }
      if (state.self) {
        if (state.self.slot === msg.previousOpSlot) state.self.isChannelOp = false;
        if (state.self.slot === msg.newOpSlot) state.self.isChannelOp = true;
        updateHeader();
      }
      renderUsers();
      appendSystemLine(
        `${msg.newOpNick} is now channel operator of #${msg.channelName}.`,
        'system',
        msg.ts
      );
      return;

    case 'channel_password_changed':
      if (state.channels.has(msg.channelNumber)) {
        state.channels.get(msg.channelNumber).hasPassword = Boolean(msg.hasPassword);
      }
      renderChannels();
      updateHeader();
      if (opSettingsModal.open) {
        opSettingsModal.close();
      }
      appendSystemLine(
        msg.hasPassword
          ? `Channel #${msg.channelName} is now password-protected.`
          : `Password protection was removed from #${msg.channelName}.`,
        'system',
        msg.ts
      );
      return;

    case 'channel_invite':
      showInviteBanner(msg);
      appendSystemLine(
        msg.password
          ? `${msg.inviterNick} invited you to #${msg.channelName} (channel #${msg.channelNumber}, password included).`
          : `${msg.inviterNick} invited you to #${msg.channelName} (channel #${msg.channelNumber}).`,
        'system',
        msg.ts
      );
      noteIncomingActivity(true, '');
      return;

    case 'user_promoted':
      if (state.users.has(msg.slot)) {
        state.users.get(msg.slot).role = 'Admin';
      }
      if (msg.self && state.self) {
        state.self.role = 'Admin';
        updateHeader();
        syncSettingsModalState();
      }
      renderUsers();
      appendSystemLine(`(${msg.slot}) ${msg.nick} was promoted to Admin.`, 'system', msg.ts);
      return;

    case 'user_role_changed':
      if (state.users.has(msg.slot)) {
        state.users.get(msg.slot).role = msg.role || 'User';
        renderUsers();
      }
      return;

    case 'user_renamed':
      if (state.users.has(msg.slot)) {
        state.users.get(msg.slot).nick = msg.newNick;
      }
      if (msg.self && state.self) {
        state.self.nick = msg.newNick;
        try { localStorage.setItem(NICK_STORAGE_KEY, msg.newNick); } catch { }
        updateHeader();
        syncSettingsModalState();
      }
      renderUsers();
      appendSystemLine(`${msg.oldNick} is now known as ${msg.newNick}.`, 'system', msg.ts);
      return;

    case 'role_updated':
      if (state.self) {
        state.self.role = msg.role;
        if (state.users.has(state.self.slot)) {
          state.users.get(state.self.slot).role = msg.role;
        }
        updateHeader();
        renderChannels();
        renderUsers();
        syncSettingsModalState();
      }
      appendSystemLine(msg.message || `Account role updated to ${msg.role}.`, 'system', msg.ts);
      return;

    case 'prefs_updated':
      state.prefs.sayVerb = msg.sayVerb || 'says';
      state.prefs.whisperVerb = msg.whisperVerb || 'whispers';
      syncSettingsModalState();
      return;

    case 'system':
      appendSystemLine(msg.text || '', msg.severity || 'system', msg.ts);
      return;

    case 'error':
      handleErrorEvent(msg);
      return;

    case 'pong':
      return;
  }
}

function handleErrorEvent(msg) {
  if (!state.authenticated) {
    setConnectBusy(false);
    showLoginError(msg.message || 'Connection rejected.');
    return;
  }

  if (msg.code === 'wrong_channel_password' && typeof msg.channelNumber === 'number') {
    const ch = state.channels.get(msg.channelNumber);
    openJoinPasswordModal(
      msg.channelNumber,
      ch ? ch.name : `Channel #${msg.channelNumber}`,
      msg.message || 'Incorrect channel password.'
    );
    return;
  }

  if (createChannelModal.open && (msg.code === 'channel_exists' || msg.code === 'invalid_channel_name' || msg.code === 'registration_required' || msg.code === 'channel_limit_reached')) {
    createChannelError.textContent = msg.message || 'Could not create channel.';
    createChannelError.hidden = false;
    return;
  }

  if (settingsModal.open) {
    settingsFeedback.textContent = msg.message || 'Action failed.';
    settingsFeedback.hidden = false;
  }

  appendSystemLine(msg.message || 'An error occurred.', 'error', msg.ts);
}

function onWelcome(msg) {
  state.authenticated = true;
  state.unreadCount = 0;
  setConnectBusy(false);
  passwordInput.value = '';
  hideLoginError();
  hideInviteBanner();

  try {
    if (msg.self && msg.self.nick) {
      localStorage.setItem(NICK_STORAGE_KEY, msg.self.nick);
    }
  } catch {
    // Ignore storage errors
  }

  timeline.replaceChildren();
  connectionBanner.hidden = true;
  messageInput.disabled = false;
  sendBtn.disabled = false;

  applyStateSnapshot(msg);

  loginView.hidden = true;
  chatView.hidden = false;

  if (msg.banner) {
    appendBanner(msg.banner);
  }
  appendSystemLine(
    `Connected as (${state.self.slot}) ${state.self.nick} [${state.self.role}] in #${state.self.channelName}. Type .h or /help for commands.`,
    'system',
    msg.ts
  );

  messageInput.focus();
}

function applyStateSnapshot(msg) {
  state.self = msg.self || state.self;
  if (msg.prefs) {
    state.prefs.sayVerb = msg.prefs.sayVerb || 'says';
    state.prefs.whisperVerb = msg.prefs.whisperVerb || 'whispers';
  }

  state.users.clear();
  if (Array.isArray(msg.users)) {
    for (const user of msg.users) {
      state.users.set(user.slot, user);
    }
  }

  state.channels.clear();
  if (Array.isArray(msg.channels)) {
    for (const ch of msg.channels) {
      state.channels.set(ch.number, { ...ch });
    }
  }

  syncChannelCountsAndPrune();
  updateHeader();
  renderChannels();
  renderUsers();
  syncSettingsModalState();
}

function updateHeader() {
  if (!state.self) {
    return;
  }

  const chNo = state.self.channelNumber || 0;
  const chObj = state.channels.get(chNo);
  const chanDisplay = `#${state.self.channelName || 'Lobby'}`;

  channelTitle.textContent = chanDisplay;
  channelLockBadge.hidden = !(chObj && chObj.hasPassword);
  opSettingsBtn.hidden = !(chNo > 0 && state.self.isChannelOp);
  leaveChannelBtn.hidden = !(chNo > 0);

  selfBadge.textContent = `(${state.self.slot}) ${state.self.nick} · ${state.self.role}${state.self.isChannelOp ? ' · OP' : ''}`;
  messageInput.placeholder = `Message ${chanDisplay} — Tab completes slots/nicks, Up/Down for history, .h for help`;
  updateDocumentTitle();
}

function showDisconnectedBanner(reasonText) {
  connectionBannerText.textContent = reasonText;
  connectionBanner.hidden = false;
  messageInput.disabled = true;
  sendBtn.disabled = true;
}

function returnToLoginView() {
  closeAllModals();
  closeExistingSocket(true);
  closeDrawers();
  hideInviteBanner();
  state.unreadCount = 0;
  chatView.hidden = true;
  loginView.hidden = false;
  connectionBanner.hidden = true;
  updateDocumentTitle();
  loadServerInfo();
  nickInput.focus();
}

// --- Invite Banner ---

function showInviteBanner(invite) {
  state.pendingInvite = invite;
  inviteBannerText.textContent = `${invite.inviterNick} invited you to #${invite.channelName} (channel #${invite.channelNumber}).`;
  inviteBanner.hidden = false;
}

function hideInviteBanner() {
  state.pendingInvite = null;
  inviteBanner.hidden = true;
}

// --- Timeline Rendering (100% textContent, zero innerHTML) ---

function formatLocalTime(isoTs) {
  const date = isoTs ? new Date(isoTs) : new Date();
  if (Number.isNaN(date.getTime())) {
    return '';
  }
  return date.toLocaleTimeString('en-US', {
    hour12: false,
    hour: '2-digit',
    minute: '2-digit',
    second: '2-digit'
  });
}

function createTimeNode(isoTs) {
  const span = document.createElement('span');
  span.className = 'msg-time';
  span.textContent = `[${formatLocalTime(isoTs)}]`;
  span.hidden = !state.showTimestamps;
  return span;
}

function isNearBottom() {
  return timeline.scrollHeight - timeline.scrollTop - timeline.clientHeight < 64;
}

function appendRow(row) {
  const shouldScroll = isNearBottom();
  timeline.appendChild(row);

  while (timeline.childElementCount > MAX_TIMELINE_NODES) {
    timeline.removeChild(timeline.firstElementChild);
  }

  if (shouldScroll) {
    timeline.scrollTop = timeline.scrollHeight;
    scrollBottomBtn.hidden = true;
  } else {
    scrollBottomBtn.hidden = false;
  }
}

function appendBanner(bannerText) {
  const row = document.createElement('div');
  row.className = 'msg-row msg-banner';
  const pre = document.createElement('pre');
  pre.textContent = bannerText;
  row.appendChild(pre);
  appendRow(row);
}

function appendChannelMessage(msg) {
  const row = document.createElement('div');
  row.className = 'msg-row';
  if (msg.self) row.classList.add('msg-self');
  if (msg.isAction) row.classList.add('msg-action');

  row.appendChild(createTimeNode(msg.ts));

  const senderSlot = msg.sender ? msg.sender.slot : 0;
  const senderNick = msg.sender ? msg.sender.nick : 'unknown';

  if (msg.isAction) {
    const body = document.createElement('span');
    body.textContent = `* (${senderSlot}) ${senderNick} ${msg.text}`;
    row.appendChild(body);
  } else {
    const slotEl = document.createElement('span');
    slotEl.className = 'msg-slot';
    slotEl.textContent = `(${senderSlot})`;

    const nickEl = document.createElement('span');
    nickEl.className = 'msg-nick';
    nickEl.textContent = senderNick;

    const verbEl = document.createElement('span');
    verbEl.className = 'msg-verb';
    verbEl.textContent = ` ${msg.verb || 'says'}: `;

    const textEl = document.createElement('span');
    textEl.textContent = msg.text || '';

    row.append(slotEl, nickEl, verbEl, textEl);
  }

  appendRow(row);
}

function appendWhisperMessage(msg) {
  const row = document.createElement('div');
  row.className = 'msg-row msg-whisper';
  row.appendChild(createTimeNode(msg.ts));

  const peerSlot = msg.peer ? msg.peer.slot : 0;
  const peerNick = msg.peer ? msg.peer.nick : 'unknown';

  const label = document.createElement('span');
  label.className = 'msg-nick';
  label.textContent = msg.direction === 'out'
    ? `You whisper to (${peerSlot}) ${peerNick}: `
    : `(${peerSlot}) ${peerNick} ${msg.verb || 'whispers'}: `;

  const body = document.createElement('span');
  body.textContent = msg.text || '';

  row.append(label, body);
  appendRow(row);
}

function appendSystemLine(text, severity, isoTs) {
  const row = document.createElement('div');
  if (severity === 'error') row.className = 'msg-row msg-error';
  else if (severity === 'warn') row.className = 'msg-row msg-warn';
  else row.className = 'msg-row msg-system';

  row.appendChild(createTimeNode(isoTs));

  const body = document.createElement('span');
  body.textContent = text;
  row.appendChild(body);
  appendRow(row);
}

// --- Channel Sidebar Rendering ---

function renderChannels() {
  const sorted = Array.from(state.channels.values()).sort((a, b) => a.number - b.number);
  sidebarChannelCount.textContent = String(sorted.length);

  const isGuest = !state.self || state.self.role === 'Guest';
  createChannelBtn.disabled = isGuest;
  createChannelBtn.title = isGuest
    ? 'Log in or register an account to create channels'
    : 'Create a new channel';
  channelGuestHint.hidden = !isGuest;

  channelList.replaceChildren();

  for (const ch of sorted) {
    const li = document.createElement('li');
    const btn = document.createElement('button');
    btn.type = 'button';
    btn.className = 'channel-item';

    const isActive = Boolean(state.self && state.self.channelNumber === ch.number);
    if (isActive) {
      btn.classList.add('active');
      btn.setAttribute('aria-current', 'page');
    }

    btn.addEventListener('click', () => {
      closeDrawers();
      if (isActive) {
        return;
      }
      if (ch.number > 0 && state.self && state.self.role === 'Guest') {
        appendSystemLine('Log in or register an account in Settings to join custom channels.', 'warn');
        return;
      }
      if (ch.hasPassword) {
        openJoinPasswordModal(ch.number, ch.name, null);
      } else {
        sendJson({ type: 'channel_join', channelNumber: ch.number });
      }
    });

    const main = document.createElement('span');
    main.className = 'channel-item-main';

    const numEl = document.createElement('span');
    numEl.className = 'channel-num';
    numEl.textContent = `(${ch.number})`;

    const nameEl = document.createElement('span');
    nameEl.className = 'channel-name';
    nameEl.textContent = `#${ch.name}`;

    main.append(numEl, nameEl);

    const meta = document.createElement('span');
    meta.className = 'channel-meta';

    if (ch.hasPassword) {
      const lockBadge = document.createElement('span');
      lockBadge.className = 'badge badge-op';
      lockBadge.textContent = 'KEY';
      lockBadge.title = 'Password-protected channel';
      meta.appendChild(lockBadge);
    }

    const countEl = document.createElement('span');
    countEl.textContent = String(ch.userCount || 0);
    countEl.title = `${ch.userCount || 0} online`;
    meta.appendChild(countEl);

    btn.append(main, meta);
    li.appendChild(btn);
    channelList.appendChild(li);
  }
}

// --- Online Users Sidebar (Grouped by Current vs. Other Channels) ---

function renderUsers() {
  const sorted = Array.from(state.users.values()).sort((a, b) => a.slot - b.slot);
  const countStr = String(sorted.length);
  mobileUserCount.textContent = countStr;
  sidebarUserCount.textContent = countStr;

  userListContainer.replaceChildren();

  const currentChNo = state.self ? state.self.channelNumber : 0;
  const currentChName = state.self ? state.self.channelName : 'Lobby';
  const inRoom = sorted.filter((u) => u.channelNumber === currentChNo);
  const inOther = sorted.filter((u) => u.channelNumber !== currentChNo);

  appendUserGroup(`In #${currentChName} (${inRoom.length})`, inRoom, false);
  if (inOther.length > 0) {
    appendUserGroup(`Other Channels (${inOther.length})`, inOther, true);
  }
}

function appendUserGroup(label, users, showChannelTag) {
  const heading = document.createElement('p');
  heading.className = 'user-group-label';
  heading.textContent = label;
  userListContainer.appendChild(heading);

  const ul = document.createElement('ul');
  ul.className = 'user-list';

  for (const user of users) {
    const li = document.createElement('li');
    const btn = document.createElement('button');
    btn.type = 'button';
    btn.className = 'user-item';

    const isSelf = Boolean(state.self && user.slot === state.self.slot);
    if (isSelf) {
      btn.disabled = true;
      btn.title = 'This is you';
    } else {
      btn.title = `Open actions for (${user.slot}) ${user.nick}`;
      btn.addEventListener('click', () => {
        closeDrawers();
        openUserActionModal(user);
      });
    }

    const main = document.createElement('span');
    main.className = 'user-item-main';

    const slotEl = document.createElement('span');
    slotEl.className = 'user-slot';
    slotEl.textContent = `(${user.slot})`;

    const nickEl = document.createElement('span');
    nickEl.className = 'user-nick';
    nickEl.textContent = isSelf ? `${user.nick} (you)` : user.nick;

    main.append(slotEl, nickEl);

    if (showChannelTag) {
      const chTag = document.createElement('span');
      chTag.className = 'user-channel-tag';
      chTag.textContent = `#${user.channelName}`;
      main.appendChild(chTag);
    }

    const badges = document.createElement('span');
    badges.className = 'user-badges';

    if (user.isChannelOp) {
      const opBadge = document.createElement('span');
      opBadge.className = 'badge badge-op';
      opBadge.textContent = 'OP';
      badges.appendChild(opBadge);
    }

    const roleBadge = document.createElement('span');
    const roleLower = (user.role || 'Guest').toLowerCase();
    roleBadge.className = `badge badge-${roleLower}`;
    roleBadge.textContent = user.role === 'Admin' ? 'A' : user.role === 'User' ? 'U' : 'G';
    roleBadge.title = user.role || 'Guest';
    badges.appendChild(roleBadge);

    btn.append(main, badges);
    li.appendChild(btn);
    ul.appendChild(li);
  }

  userListContainer.appendChild(ul);
}

// --- Modals ---

function closeAllModals() {
  for (const dlg of [createChannelModal, joinPasswordModal, opSettingsModal, settingsModal, userActionModal]) {
    if (dlg && dlg.open) {
      dlg.close();
    }
  }
}

function openCreateChannelModal() {
  createChannelError.hidden = true;
  newChannelNameInput.value = '';
  createChannelModal.showModal();
  newChannelNameInput.focus();
}

function openJoinPasswordModal(channelNumber, channelName, errorText) {
  state.pendingJoinChannel = { channelNumber, channelName };
  joinPasswordPrompt.textContent = `Enter the password for #${channelName} (channel #${channelNumber}).`;
  joinChannelPasswordInput.value = '';
  if (errorText) {
    joinPasswordError.textContent = errorText;
    joinPasswordError.hidden = false;
  } else {
    joinPasswordError.hidden = true;
  }
  if (!joinPasswordModal.open) {
    joinPasswordModal.showModal();
  }
  joinChannelPasswordInput.focus();
}

function openOpSettingsModal() {
  if (!state.self || !state.self.isChannelOp || state.self.channelNumber === 0) {
    return;
  }
  const ch = state.channels.get(state.self.channelNumber);
  const lockText = ch && ch.hasPassword ? 'currently password-protected' : 'currently open (no password)';
  opSettingsChannel.textContent = `Managing #${state.self.channelName} (${lockText}).`;
  opNewPasswordInput.value = '';
  opRemovePasswordBtn.disabled = !(ch && ch.hasPassword);
  opSettingsModal.showModal();
  opNewPasswordInput.focus();
}

function syncSettingsModalState() {
  if (!state.self) {
    return;
  }
  settingsSessionSummary.textContent = `Signed in as (${state.self.slot}) ${state.self.nick} · Role: ${state.self.role} · Channel: #${state.self.channelName}`;
  settingsGuestControls.hidden = state.self.role !== 'Guest';
  settingsAdminControls.hidden = state.self.role !== 'Admin';
  settingsSayVerbInput.value = state.prefs.sayVerb || 'says';
  settingsWhisperVerbInput.value = state.prefs.whisperVerb || 'whispers';
  settingsTimestampsToggle.checked = state.showTimestamps;
  settingsSoundToggle.checked = state.soundEnabled;
}

function openSettingsModal() {
  settingsFeedback.hidden = true;
  settingsNickInput.value = '';
  settingsAccountPasswordInput.value = '';
  settingsAdminUsernameInput.value = '';
  syncSettingsModalState();
  settingsModal.showModal();
}

function openUserActionModal(user) {
  state.selectedUserSlot = user.slot;
  userActionHeading.textContent = `(${user.slot}) ${user.nick}`;
  userActionMeta.textContent = `Role: ${user.role}${user.isChannelOp ? ' · Channel OP' : ''} · In #${user.channelName}`;

  userActionButtons.replaceChildren();

  const addAction = (label, className, onClick) => {
    const btn = document.createElement('button');
    btn.type = 'button';
    btn.className = `btn ${className} btn-full`;
    btn.textContent = label;
    btn.addEventListener('click', () => {
      userActionModal.close();
      onClick();
    });
    userActionButtons.appendChild(btn);
  };

  addAction(`Whisper to ${user.nick}`, 'btn-primary', () => {
    messageInput.value = `!${user.slot} `;
    messageInput.focus();
  });

  if (state.self && state.self.isChannelOp && state.self.channelNumber > 0) {
    if (user.channelNumber !== state.self.channelNumber) {
      addAction(`Invite to #${state.self.channelName}`, 'btn-ghost', () => {
        sendJson({ type: 'channel_invite', targetSlot: user.slot });
      });
    } else {
      addAction(`Transfer Channel OP to ${user.nick}`, 'btn-ghost', () => {
        sendJson({ type: 'channel_op', targetSlot: user.slot });
      });
      addAction(`Kick ${user.nick} to #Lobby`, 'btn-danger-ghost', () => {
        sendJson({ type: 'channel_kick', targetSlot: user.slot });
      });
    }
  }

  if (state.self && state.self.role === 'Admin') {
    if (user.role === 'User') {
      addAction(`Grant Admin Privileges to ${user.nick}`, 'btn-ghost', () => {
        sendJson({ type: 'admin_grant', username: user.nick });
      });
    }
    addAction(`Drop ${user.nick} from Chat`, 'btn-danger-ghost', () => {
      sendJson({ type: 'admin_drop', targetSlot: user.slot });
    });
  }

  userActionModal.showModal();
}

// --- Mobile Drawers ---

function openChannelDrawer() {
  closeDrawers();
  channelSidebar.classList.add('open');
  drawerBackdrop.hidden = false;
  channelsDrawerBtn.setAttribute('aria-expanded', 'true');
}

function openUserDrawer() {
  closeDrawers();
  userSidebar.classList.add('open');
  drawerBackdrop.hidden = false;
  usersDrawerBtn.setAttribute('aria-expanded', 'true');
}

function closeDrawers() {
  channelSidebar.classList.remove('open');
  userSidebar.classList.remove('open');
  drawerBackdrop.hidden = true;
  channelsDrawerBtn.setAttribute('aria-expanded', 'false');
  usersDrawerBtn.setAttribute('aria-expanded', 'false');
}

// --- Tab Completion & Input History ---

function isSensitiveCommand(text) {
  return /^(\.(li|re|p)\b|\/(login|register)\b)/i.test(text.trim());
}

function pushInputHistory(text) {
  const trimmed = text.trim();
  if (!trimmed || isSensitiveCommand(trimmed)) {
    return;
  }
  if (state.history[state.history.length - 1] !== trimmed) {
    state.history.push(trimmed);
    if (state.history.length > MAX_INPUT_HISTORY) {
      state.history.shift();
    }
  }
  state.historyIndex = -1;
  state.historyDraft = '';
}

function handleHistoryKey(direction) {
  if (state.history.length === 0) {
    return;
  }

  if (direction === 'up') {
    if (state.historyIndex === -1) {
      state.historyDraft = messageInput.value;
      state.historyIndex = state.history.length - 1;
    } else if (state.historyIndex > 0) {
      state.historyIndex -= 1;
    }
    messageInput.value = state.history[state.historyIndex];
  } else if (direction === 'down') {
    if (state.historyIndex === -1) {
      return;
    }
    if (state.historyIndex < state.history.length - 1) {
      state.historyIndex += 1;
      messageInput.value = state.history[state.historyIndex];
    } else {
      state.historyIndex = -1;
      messageInput.value = state.historyDraft;
    }
  }

  const end = messageInput.value.length;
  messageInput.setSelectionRange(end, end);
}

function handleTabCompletion() {
  const val = messageInput.value;
  const cursor = messageInput.selectionStart ?? val.length;
  const before = val.slice(0, cursor);
  const after = val.slice(cursor);

  // Classic NCC BBS <slot>[TAB] completion
  const slotOnlyMatch = /^(\d+)$/.exec(before.trim());
  if (slotOnlyMatch && before === slotOnlyMatch[1]) {
    const slotNum = Number.parseInt(slotOnlyMatch[1], 10);
    const matched = state.users.get(slotNum);
    if (matched) {
      const replacement = `${matched.nick}: `;
      messageInput.value = replacement + after;
      messageInput.setSelectionRange(replacement.length, replacement.length);
      state.tabCycle = null;
      return;
    }
  }

  // Continue existing nick cycle
  if (state.tabCycle && val === state.tabCycle.lastValue) {
    state.tabCycle.index = (state.tabCycle.index + 1) % state.tabCycle.matches.length;
    const nick = state.tabCycle.matches[state.tabCycle.index];
    const suffix = state.tabCycle.atLineStart ? ': ' : ' ';
    const nextBefore = state.tabCycle.prefixStart + nick + suffix;
    messageInput.value = nextBefore + state.tabCycle.after;
    messageInput.setSelectionRange(nextBefore.length, nextBefore.length);
    state.tabCycle.lastValue = messageInput.value;
    return;
  }

  const tokenMatch = /(^|\s)([^\s]+)$/.exec(before);
  if (!tokenMatch) {
    return;
  }

  const leadingSpace = tokenMatch[1];
  const token = tokenMatch[2];
  const tokenStart = before.length - token.length;
  const atLineStart = tokenStart === 0;
  const lowerToken = token.toLowerCase();

  const matches = Array.from(state.users.values())
    .map((u) => u.nick)
    .filter((n) => n && n.toLowerCase().startsWith(lowerToken))
    .sort((a, b) => a.localeCompare(b, 'en-US'));

  if (matches.length === 0) {
    state.tabCycle = null;
    return;
  }

  const prefixStart = before.slice(0, tokenStart);
  const suffix = atLineStart && !leadingSpace ? ': ' : ' ';
  const nextBefore = prefixStart + matches[0] + suffix;
  messageInput.value = nextBefore + after;
  messageInput.setSelectionRange(nextBefore.length, nextBefore.length);

  state.tabCycle = {
    prefixStart,
    after,
    atLineStart: atLineStart && !leadingSpace,
    matches,
    index: 0,
    lastValue: messageInput.value
  };
}

// --- Full Composer & Command Parser ---

function parseTargetSlotOrNick(token) {
  if (/^\d+$/.test(token)) {
    return { targetSlot: Number.parseInt(token, 10) };
  }
  return { targetNick: token };
}

function handleComposerSubmit(raw) {
  const text = raw.trim();
  if (!text || !state.authenticated) {
    return;
  }

  pushInputHistory(text);
  state.tabCycle = null;

  // Whisper by slot: !<slot> <message>
  const slotMatch = /^!(\d+)(?:\s+(.*))?$/.exec(text);
  if (slotMatch) {
    const targetSlot = Number.parseInt(slotMatch[1], 10);
    const body = (slotMatch[2] || '').trim();
    if (!body) {
      appendSystemLine('Usage: !<slot> <message>', 'warn');
      return;
    }
    sendJson({ type: 'whisper', targetSlot, text: body });
    return;
  }

  // Slash commands
  if (text.startsWith('/')) {
    const spaceIdx = text.indexOf(' ');
    const cmd = (spaceIdx === -1 ? text.slice(1) : text.slice(1, spaceIdx)).toLowerCase();
    const rest = spaceIdx === -1 ? '' : text.slice(spaceIdx + 1).trim();

    switch (cmd) {
      case 'me':
        if (!rest) { appendSystemLine('Usage: /me <action>', 'warn'); return; }
        sendJson({ type: 'say', text: rest, isAction: true });
        return;

      case 'msg':
      case 'w':
      case 'whisper': {
        const m = /^(\S+)\s+(.+)$/.exec(rest);
        if (!m) { appendSystemLine('Usage: /msg <nickname> <message>', 'warn'); return; }
        sendJson({ type: 'whisper', ...parseTargetSlotOrNick(m[1]), text: m[2].trim() });
        return;
      }

      case 'join': {
        if (!rest) { appendSystemLine('Usage: /join <#channel|number> [password]', 'warn'); return; }
        const parts = rest.split(/\s+/);
        const chanToken = parts[0];
        const pw = parts.length > 1 ? parts.slice(1).join(' ') : '';
        if (/^\d+$/.test(chanToken)) {
          sendJson({ type: 'channel_join', channelNumber: Number.parseInt(chanToken, 10), password: pw });
        } else {
          sendJson({ type: 'channel_join', channelName: chanToken, password: pw });
        }
        return;
      }

      case 'part':
      case 'leave':
        sendJson({ type: 'channel_leave' });
        return;

      case 'invite':
        if (!rest) { appendSystemLine('Usage: /invite <nickname|slot>', 'warn'); return; }
        sendJson({ type: 'channel_invite', ...parseTargetSlotOrNick(rest.split(/\s+/)[0]) });
        return;

      case 'kick':
        if (!rest) { appendSystemLine('Usage: /kick <nickname|slot>', 'warn'); return; }
        sendJson({ type: 'channel_kick', ...parseTargetSlotOrNick(rest.split(/\s+/)[0]) });
        return;

      case 'kill':
        if (!rest) { appendSystemLine('Usage: /kill <nickname|slot>', 'warn'); return; }
        sendJson({ type: 'admin_drop', ...parseTargetSlotOrNick(rest.split(/\s+/)[0]) });
        return;

      case 'nick':
        if (!rest) { appendSystemLine('Usage: /nick <newNickname>', 'warn'); return; }
        sendJson({ type: 'nick', nick: rest.split(/\s+/)[0] });
        return;

      case 'login':
        if (rest.length < 3) { appendSystemLine('Usage: /login <password>', 'warn'); return; }
        sendJson({ type: 'login', password: rest });
        return;

      case 'register':
        if (rest.length < 3) { appendSystemLine('Usage: /register <password>', 'warn'); return; }
        sendJson({ type: 'register', password: rest });
        return;

      case 'help':
        showInlineHelp();
        return;

      case 'quit':
        disconnectCleanly(rest);
        return;

      default:
        appendSystemLine(`Unknown command /${cmd}. Type .h or /help for available commands.`, 'warn');
        return;
    }
  }

  // Classic dot commands
  if (text.startsWith('.') && text.length >= 2) {
    const spaceIdx = text.indexOf(' ');
    const cmd = (spaceIdx === -1 ? text.slice(1) : text.slice(1, spaceIdx)).toLowerCase();
    const rest = spaceIdx === -1 ? '' : text.slice(spaceIdx + 1).trim();

    switch (cmd) {
      case 'h':
      case 'hc':
        showInlineHelp();
        return;

      case 't':
        setShowTimestamps(!state.showTimestamps);
        appendSystemLine(`Timestamps ${state.showTimestamps ? 'enabled' : 'disabled'}.`, 'system');
        return;

      case 's':
      case 'sx':
        showInlineStatus();
        return;

      case 'li':
        if (rest.length < 3) { appendSystemLine('Usage: .li <password>', 'warn'); return; }
        sendJson({ type: 'login', password: rest });
        return;

      case 're':
        if (rest.length < 3) { appendSystemLine('Usage: .re <password>', 'warn'); return; }
        sendJson({ type: 'register', password: rest });
        return;

      case 'cr':
        if (!rest) { appendSystemLine('Usage: .cr <channelName>', 'warn'); return; }
        sendJson({ type: 'channel_create', name: rest });
        return;

      case 'c': {
        if (!rest) { appendSystemLine('Usage: .c <channelNumber>[,<password>]', 'warn'); return; }
        const commaIdx = rest.indexOf(',');
        const numPart = (commaIdx === -1 ? rest : rest.slice(0, commaIdx)).trim();
        const pwPart = commaIdx === -1 ? '' : rest.slice(commaIdx + 1).trim();
        if (!/^\d+$/.test(numPart)) {
          sendJson({ type: 'channel_join', channelName: numPart, password: pwPart });
        } else {
          sendJson({ type: 'channel_join', channelNumber: Number.parseInt(numPart, 10), password: pwPart });
        }
        return;
      }

      case 'p':
        if (!rest) { appendSystemLine('Usage: .p <password>', 'warn'); return; }
        sendJson({ type: 'channel_password', password: rest });
        return;

      case 'un':
        sendJson({ type: 'channel_password', password: '' });
        return;

      case 'in':
        if (!rest) { appendSystemLine('Usage: .in <slot|nickname>', 'warn'); return; }
        sendJson({ type: 'channel_invite', ...parseTargetSlotOrNick(rest.split(/\s+/)[0]) });
        return;

      case 'dc':
        if (!rest) { appendSystemLine('Usage: .dc <slot|nickname>', 'warn'); return; }
        sendJson({ type: 'channel_kick', ...parseTargetSlotOrNick(rest.split(/\s+/)[0]) });
        return;

      case 'cm':
        if (!rest) { appendSystemLine('Usage: .cm <slot|nickname>', 'warn'); return; }
        sendJson({ type: 'channel_op', ...parseTargetSlotOrNick(rest.split(/\s+/)[0]) });
        return;

      case 'ad':
        if (!rest) { appendSystemLine('Usage: .ad <username>', 'warn'); return; }
        sendJson({ type: 'admin_grant', username: rest.split(/\s+/)[0] });
        return;

      case 'du':
        if (!rest) { appendSystemLine('Usage: .du <slot|nickname>', 'warn'); return; }
        sendJson({ type: 'admin_drop', ...parseTargetSlotOrNick(rest.split(/\s+/)[0]) });
        return;

      case 'ns':
        sendJson({ type: 'prefs', sayVerb: rest || 'says' });
        return;

      case 'nw':
        sendJson({ type: 'prefs', whisperVerb: rest || 'whispers' });
        return;

      case 'x':
        disconnectCleanly('User exited');
        return;
    }
  }

  // Standard channel message
  sendJson({ type: 'say', text });
}

function showInlineHelp() {
  const lines = [
    'Available commands:',
    '  !<slot> <message>            Whisper a user by slot number (Tab completes slot or nick)',
    '  /msg <nick> <message>        Whisper a user by nickname',
    '  /me <action>                 Send an action message',
    '  .re <pw> | .li <pw>          Register or log in your account',
    '  /nick <newNick>              Rename yourself (Guests only)',
    '  .cr <name>                   Create a new channel (registered users)',
    '  .c <no>[,<pw>] | /join <#ch> Switch to a channel (0 = Lobby)',
    '  /part                        Return to #Lobby',
    '  .p <pw> | .un                Set or remove channel password (Channel OP)',
    '  .in <id> | .dc <id> | .cm <id>  Invite, kick to Lobby, or transfer OP (Channel OP)',
    '  .ad <user> | .du <id>        Grant Admin or drop user from chat (Admin)',
    '  .ns <verb> | .nw <verb>      Customize normal speech or whisper verb',
    '  .s | .t | .x                 Show online users, toggle timestamps, or disconnect'
  ];
  for (const line of lines) {
    appendSystemLine(line, 'system');
  }
}

function showInlineStatus() {
  const sorted = Array.from(state.users.values()).sort((a, b) => a.slot - b.slot);
  appendSystemLine(`Online users (${sorted.length}):`, 'system');
  for (const u of sorted) {
    const flags = `${u.role}${u.isChannelOp ? ', OP' : ''}`;
    appendSystemLine(`  (${u.slot}) ${u.nick} — #${u.channelName} (${u.channelNumber}) [${flags}]`, 'system');
  }
}

function disconnectCleanly(reason) {
  if (state.ws && state.ws.readyState === WebSocket.OPEN) {
    state.intentionalClose = true;
    sendJson({ type: 'quit', reason: reason || 'User exited' });
  }
  returnToLoginView();
}

// --- Event Listeners & Bootstrap ---

for (const btn of themeToggleButtons) {
  btn.addEventListener('click', toggleTheme);
}

for (const btn of authTabButtons) {
  btn.addEventListener('click', () => setAuthMode(btn.dataset.authMode));
}

// Generic modal close buttons & backdrop click
for (const btn of document.querySelectorAll('[data-close-modal]')) {
  btn.addEventListener('click', () => {
    const dlg = btn.closest('dialog');
    if (dlg && dlg.open) {
      dlg.close();
    }
  });
}

for (const dlg of [createChannelModal, joinPasswordModal, opSettingsModal, settingsModal, userActionModal]) {
  dlg.addEventListener('click', (event) => {
    if (event.target === dlg) {
      dlg.close();
    }
  });
}

loginForm.addEventListener('submit', (event) => {
  event.preventDefault();
  const nick = nickInput.value.trim();
  const password = passwordInput.value.trim();

  if (nick.length < 3 || nick.length > 20) {
    showLoginError('Nickname must be between 3 and 20 characters.');
    nickInput.focus();
    return;
  }

  if ((state.authMode === 'login' || state.authMode === 'register') && password.length < 3) {
    showLoginError('Password must be at least 3 characters long.');
    passwordInput.focus();
    return;
  }

  connectAndAuth(nick, state.authMode, password);
});

composer.addEventListener('submit', (event) => {
  event.preventDefault();
  const value = messageInput.value;
  messageInput.value = '';
  handleComposerSubmit(value);
  messageInput.focus();
});

messageInput.addEventListener('keydown', (event) => {
  if (event.key === 'Tab') {
    event.preventDefault();
    handleTabCompletion();
    return;
  }

  state.tabCycle = null;

  if (event.key === 'ArrowUp') {
    event.preventDefault();
    handleHistoryKey('up');
  } else if (event.key === 'ArrowDown') {
    event.preventDefault();
    handleHistoryKey('down');
  }
});

// Header & Sidebar Controls
createChannelBtn.addEventListener('click', openCreateChannelModal);
opSettingsBtn.addEventListener('click', openOpSettingsModal);
leaveChannelBtn.addEventListener('click', () => sendJson({ type: 'channel_leave' }));
settingsBtn.addEventListener('click', openSettingsModal);
sidebarSettingsBtn.addEventListener('click', () => {
  closeDrawers();
  openSettingsModal();
});

channelsDrawerBtn.addEventListener('click', () => {
  if (channelSidebar.classList.contains('open')) closeDrawers();
  else openChannelDrawer();
});
closeChannelsBtn.addEventListener('click', closeDrawers);

usersDrawerBtn.addEventListener('click', () => {
  if (userSidebar.classList.contains('open')) closeDrawers();
  else openUserDrawer();
});
closeUsersBtn.addEventListener('click', closeDrawers);
drawerBackdrop.addEventListener('click', closeDrawers);

disconnectBtn.addEventListener('click', () => disconnectCleanly('Disconnected'));
reconnectBtn.addEventListener('click', returnToLoginView);

inviteJoinBtn.addEventListener('click', () => {
  if (!state.pendingInvite) return;
  const inv = state.pendingInvite;
  if (state.self && state.self.role === 'Guest') {
    appendSystemLine('Log in or register an account in Settings to join custom channels.', 'warn');
    return;
  }
  sendJson({
    type: 'channel_join',
    channelNumber: inv.channelNumber,
    password: inv.password || ''
  });
});
inviteDismissBtn.addEventListener('click', hideInviteBanner);

// Modal Forms
createChannelForm.addEventListener('submit', (event) => {
  event.preventDefault();
  const name = newChannelNameInput.value.trim();
  if (name.length < 3 || name.length > 30) {
    createChannelError.textContent = 'Channel name must be between 3 and 30 characters.';
    createChannelError.hidden = false;
    return;
  }
  createChannelError.hidden = true;
  sendJson({ type: 'channel_create', name });
});

joinPasswordForm.addEventListener('submit', (event) => {
  event.preventDefault();
  if (!state.pendingJoinChannel) return;
  const pw = joinChannelPasswordInput.value;
  if (!pw) {
    joinPasswordError.textContent = 'Please enter the channel password.';
    joinPasswordError.hidden = false;
    return;
  }
  joinPasswordError.hidden = true;
  sendJson({
    type: 'channel_join',
    channelNumber: state.pendingJoinChannel.channelNumber,
    password: pw
  });
});

opPasswordForm.addEventListener('submit', (event) => {
  event.preventDefault();
  const pw = opNewPasswordInput.value.trim();
  if (!pw) {
    return;
  }
  sendJson({ type: 'channel_password', password: pw });
});

opRemovePasswordBtn.addEventListener('click', () => {
  sendJson({ type: 'channel_password', password: '' });
});

settingsNickForm.addEventListener('submit', (event) => {
  event.preventDefault();
  settingsFeedback.hidden = true;
  const nextNick = settingsNickInput.value.trim();
  if (nextNick.length < 3 || nextNick.length > 20) {
    settingsFeedback.textContent = 'Nickname must be between 3 and 20 characters.';
    settingsFeedback.hidden = false;
    return;
  }
  sendJson({ type: 'nick', nick: nextNick });
  settingsNickInput.value = '';
});

settingsLoginBtn.addEventListener('click', () => {
  settingsFeedback.hidden = true;
  const pw = settingsAccountPasswordInput.value.trim();
  if (pw.length < 3) {
    settingsFeedback.textContent = 'Password must be at least 3 characters long.';
    settingsFeedback.hidden = false;
    return;
  }
  sendJson({ type: 'login', password: pw });
  settingsAccountPasswordInput.value = '';
});

settingsRegisterBtn.addEventListener('click', () => {
  settingsFeedback.hidden = true;
  const pw = settingsAccountPasswordInput.value.trim();
  if (pw.length < 3) {
    settingsFeedback.textContent = 'Password must be at least 3 characters long.';
    settingsFeedback.hidden = false;
    return;
  }
  sendJson({ type: 'register', password: pw });
  settingsAccountPasswordInput.value = '';
});

settingsGrantAdminForm.addEventListener('submit', (event) => {
  event.preventDefault();
  settingsFeedback.hidden = true;
  const username = settingsAdminUsernameInput.value.trim();
  if (username.length < 3) {
    settingsFeedback.textContent = 'Username must be at least 3 characters long.';
    settingsFeedback.hidden = false;
    return;
  }
  sendJson({ type: 'admin_grant', username });
  settingsAdminUsernameInput.value = '';
});

settingsVerbsForm.addEventListener('submit', (event) => {
  event.preventDefault();
  settingsFeedback.hidden = true;
  sendJson({
    type: 'prefs',
    sayVerb: settingsSayVerbInput.value.trim() || 'says',
    whisperVerb: settingsWhisperVerbInput.value.trim() || 'whispers'
  });
});

settingsTimestampsToggle.addEventListener('change', () => {
  setShowTimestamps(settingsTimestampsToggle.checked);
});

settingsSoundToggle.addEventListener('change', () => {
  setSoundEnabled(settingsSoundToggle.checked);
});

scrollBottomBtn.addEventListener('click', () => {
  timeline.scrollTop = timeline.scrollHeight;
  scrollBottomBtn.hidden = true;
});

timeline.addEventListener('scroll', () => {
  if (isNearBottom()) {
    scrollBottomBtn.hidden = true;
  }
});

document.addEventListener('visibilitychange', () => {
  if (!document.hidden && state.unreadCount > 0) {
    state.unreadCount = 0;
    updateDocumentTitle();
  }
});

window.addEventListener('beforeunload', () => {
  if (state.ws && state.ws.readyState === WebSocket.OPEN) {
    state.intentionalClose = true;
    try {
      state.ws.close(1000, 'Page closed');
    } catch {
      // Ignore
    }
  }
});

// Initialize
applyTheme(getInitialTheme());
setShowTimestamps(loadBoolPref(TIMESTAMPS_STORAGE_KEY, true));
setSoundEnabled(loadBoolPref(SOUND_STORAGE_KEY, false));
setAuthMode('guest');

try {
  const savedNick = localStorage.getItem(NICK_STORAGE_KEY);
  if (savedNick) {
    nickInput.value = savedNick;
  }
} catch {
  // Ignore storage errors
}

loadServerInfo();
nickInput.focus();
