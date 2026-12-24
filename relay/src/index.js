import { DurableObject } from "cloudflare:workers";

const PALETTE = [
  "#B4F03C", "#60A5FA", "#F472B6", "#FBBF24",
  "#34D399", "#A78BFA", "#FB923C", "#22D3EE"
];

const ROOM_TTL_MS = 6 * 60 * 60 * 1000; // 6 hours auto-cleanup

function generateCode(len = 6) {
  const chars = "ABCDEFGHJKLMNPQRSTUVWXYZ23456789";
  const bytes = new Uint8Array(len);
  crypto.getRandomValues(bytes);
  let out = "";
  for (let i = 0; i < len; i++) out += chars[bytes[i] % chars.length];
  return out;
}

function randomToken(bytesLen = 16) {
  const bytes = new Uint8Array(bytesLen);
  crypto.getRandomValues(bytes);
  return Array.from(bytes, b => b.toString(16).padStart(2, "0")).join("");
}

function constantTimeEqual(a, b) {
  const enc = new TextEncoder();
  const ba = enc.encode(a || "");
  const bb = enc.encode(b || "");
  if (ba.length !== bb.length) return false;
  let diff = 0;
  for (let i = 0; i < ba.length; i++) diff |= ba[i] ^ bb[i];
  return diff === 0;
}

function escapeHtml(s) {
  return String(s || "")
    .replace(/&/g, "&amp;")
    .replace(/</g, "&lt;")
    .replace(/>/g, "&gt;")
    .replace(/"/g, "&quot;")
    .replace(/'/g, "&#39;");
}

function corsHeaders() {
  return {
    "Access-Control-Allow-Origin": "*",
    "Access-Control-Allow-Methods": "GET, POST, OPTIONS",
    "Access-Control-Allow-Headers": "Content-Type, X-Party-Password"
  };
}

/**
 * SQLite-backed Durable Object with WebSocket Hibernation API.
 * One WatchPartyRoom instance per 6-character room code.
 * Wire-compatible with Windows PC WatchPartyServer.cs, Android Lite, and iPhone Safari Web Player.
 */
export class WatchPartyRoom extends DurableObject {
  constructor(ctx, env) {
    super(ctx, env);
    ctx.blockConcurrencyWhile(async () => {
      this.ctx.storage.sql.exec(`
        CREATE TABLE IF NOT EXISTS room_meta (
          id INTEGER PRIMARY KEY CHECK (id = 1),
          room_code TEXT NOT NULL,
          host_token TEXT NOT NULL,
          host_name TEXT NOT NULL,
          password TEXT NOT NULL DEFAULT '',
          allow_anyone_control INTEGER NOT NULL DEFAULT 0,
          media_json TEXT,
          is_paused INTEGER NOT NULL DEFAULT 1,
          position_sec REAL NOT NULL DEFAULT 0,
          state_ts_ms INTEGER NOT NULL DEFAULT 0,
          seq INTEGER NOT NULL DEFAULT 0,
          color_idx INTEGER NOT NULL DEFAULT 0,
          ended INTEGER NOT NULL DEFAULT 0
        );
        CREATE TABLE IF NOT EXISTS web_sessions (
          token TEXT PRIMARY KEY,
          created_at INTEGER NOT NULL
        );
      `);
    });
  }

  getMeta() {
    const rows = this.ctx.storage.sql.exec("SELECT * FROM room_meta WHERE id = 1").toArray();
    return rows.length > 0 ? rows[0] : null;
  }

  hasValidSession(token) {
    if (!token) return false;
    const rows = this.ctx.storage.sql.exec("SELECT token FROM web_sessions WHERE token = ?", token).toArray();
    return rows.length > 0;
  }

  isAuthorized(meta, url, request) {
    if (!meta || meta.ended) return false;
    const hostToken = url.searchParams.get("hostToken") || "";
    if (hostToken && constantTimeEqual(hostToken, meta.host_token)) return true;
    if (!meta.password) return true;
    const st = url.searchParams.get("st") || "";
    if (st && this.hasValidSession(st)) return true;
    const pw = url.searchParams.get("pw") || request.headers.get("X-Party-Password") || "";
    return pw.length > 0 && constantTimeEqual(pw, meta.password);
  }

  computeCurrentPos(meta) {
    if (!meta) return 0;
    if (meta.is_paused) return Math.max(0, Number(meta.position_sec) || 0);
    const elapsed = Math.max(0, (Date.now() - Number(meta.state_ts_ms || Date.now())) / 1000);
    return Math.max(0, (Number(meta.position_sec) || 0) + elapsed);
  }

  buildSyncSnapshot(meta, type, targetMemberId, sender) {
    let media = null;
    if (meta.media_json) {
      try { media = JSON.parse(meta.media_json); } catch {}
    }
    return {
      type,
      seq: Number(meta.seq) || 0,
      memberId: targetMemberId || undefined,
      sender: sender || meta.host_name,
      roomCode: meta.room_code,
      allowAnyoneControl: meta.allow_anyone_control === 1,
      isPaused: meta.is_paused === 1,
      positionSec: this.computeCurrentPos(meta),
      media: media || undefined,
      serverTimeMs: Date.now()
    };
  }

  broadcast(payload) {
    const raw = JSON.stringify(payload);
    for (const ws of this.ctx.getWebSockets()) {
      try { ws.send(raw); } catch {}
    }
  }

  broadcastMembers() {
    const members = [];
    for (const ws of this.ctx.getWebSockets()) {
      const att = ws.deserializeAttachment();
      if (!att) continue;
      members.push({
        id: att.id,
        name: att.name,
        isHost: !!att.isHost,
        accentHex: att.accentHex || "#60A5FA",
        status: att.status || "Synced",
        driftSeconds: Number(att.driftSeconds) || 0
      });
    }
    members.sort((a, b) => (b.isHost ? 1 : 0) - (a.isHost ? 1 : 0) || a.name.localeCompare(b.name));
    this.broadcast({
      type: "members",
      members,
      serverTimeMs: Date.now()
    });
  }

  async alarm() {
    for (const ws of this.ctx.getWebSockets()) {
      try { ws.close(1000, "Room expired"); } catch {}
    }
    this.ctx.storage.sql.exec("DELETE FROM web_sessions");
    this.ctx.storage.sql.exec("DELETE FROM room_meta");
  }

  async fetch(request) {
    const url = new URL(request.url);
    const path = url.pathname;

    if (request.method === "OPTIONS") {
      return new Response(null, { status: 204, headers: corsHeaders() });
    }

    // Create / initialize room (called by Worker entrypoint POST /api/rooms)
    if (path === "/internal/create" && request.method === "POST") {
      const body = await request.json();
      const roomCode = String(body.roomCode || generateCode(6)).toUpperCase();
      const hostName = String(body.hostName || "Host").trim().slice(0, 24) || "Host";
      const password = String(body.password || "").trim();
      const allowAnyone = body.allowAnyoneControl ? 1 : 0;
      const hostToken = randomToken(20);
      const now = Date.now();

      this.ctx.storage.sql.exec("DELETE FROM web_sessions");
      this.ctx.storage.sql.exec(
        `INSERT OR REPLACE INTO room_meta
         (id, room_code, host_token, host_name, password, allow_anyone_control, media_json, is_paused, position_sec, state_ts_ms, seq, color_idx, ended)
         VALUES (1, ?, ?, ?, ?, ?, NULL, 1, 0, ?, 1, 0, 0)`,
        roomCode, hostToken, hostName, password, allowAnyone, now
      );
      await this.ctx.storage.setAlarm(now + ROOM_TTL_MS);

      return Response.json({
        roomCode,
        hostToken,
        requiresPassword: password.length > 0
      }, { headers: corsHeaders() });
    }

    const meta = this.getMeta();
    if (!meta || meta.ended) {
      if (path.startsWith("/join/")) {
        return new Response("Watch Party room not found or has ended.", { status: 404 });
      }
      return Response.json({ ok: false, error: "Watch Party room not found or ended." }, { status: 404, headers: corsHeaders() });
    }

    // GET /api/info/{room}
    if (path.startsWith("/api/info/")) {
      let title = "Live Watch Party";
      if (meta.media_json) {
        try {
          const m = JSON.parse(meta.media_json);
          if (m?.title) title = m.title;
        } catch {}
      }
      return Response.json({
        roomCode: meta.room_code,
        title,
        host: meta.host_name,
        requiresPassword: meta.password.length > 0,
        memberCount: this.ctx.getWebSockets().length
      }, { headers: corsHeaders() });
    }

    // POST /api/auth?room={room}
    if (path === "/api/auth" && request.method === "POST") {
      let provided = "";
      try {
        const body = await request.json();
        provided = String(body?.password || "").trim();
      } catch {}

      const ok = !meta.password || constantTimeEqual(provided, meta.password);
      if (!ok) {
        return Response.json({ ok: false, error: "Incorrect room password." }, { status: 401, headers: corsHeaders() });
      }

      const sessionToken = randomToken(16);
      this.ctx.storage.sql.exec("INSERT INTO web_sessions (token, created_at) VALUES (?, ?)", sessionToken, Date.now());
      return Response.json({ ok: true, sessionToken }, { headers: corsHeaders() });
    }

    // GET /join/{room} -> Password-protected Safari / Web Watch Party Player
    if (path.startsWith("/join/")) {
      return new Response(renderJoinPage(meta, url.origin), {
        status: 200,
        headers: { "Content-Type": "text/html; charset=utf-8", "Cache-Control": "no-store" }
      });
    }

    // GET /ws?room={room}&name={nick}&pw=... / &st=... / &hostToken=...
    if (path === "/ws" && request.headers.get("Upgrade")?.toLowerCase() === "websocket") {
      if (!this.isAuthorized(meta, url, request)) {
        return new Response("Unauthorized: invalid room password.", { status: 401 });
      }

      const hostToken = url.searchParams.get("hostToken") || "";
      const isHost = hostToken.length > 0 && constantTimeEqual(hostToken, meta.host_token);
      let name = (url.searchParams.get("name") || (isHost ? meta.host_name : "Friend")).trim().slice(0, 24);
      if (!name) name = "Friend";

      const nextColor = Number(meta.color_idx || 0) + 1;
      this.ctx.storage.sql.exec("UPDATE room_meta SET color_idx = ? WHERE id = 1", nextColor);

      const pair = new WebSocketPair();
      const [client, server] = Object.values(pair);

      const peer = {
        id: randomToken(4),
        name,
        isHost,
        accentHex: isHost ? "#B4F03C" : PALETTE[nextColor % PALETTE.length],
        status: "Synced",
        driftSeconds: 0
      };

      this.ctx.acceptWebSocket(server);
      server.serializeAttachment(peer);

      // Send welcome snapshot immediately
      server.send(JSON.stringify(this.buildSyncSnapshot(meta, "welcome", peer.id, meta.host_name)));
      this.broadcastMembers();

      if (!isHost) {
        this.broadcast({
          type: "system",
          text: `${peer.name} joined the watch party`,
          serverTimeMs: Date.now()
        });
      }

      await this.ctx.storage.setAlarm(Date.now() + ROOM_TTL_MS);
      return new Response(null, { status: 101, webSocket: client });
    }

    return new Response("Not found", { status: 404 });
  }

  async webSocketMessage(ws, rawMessage) {
    const meta = this.getMeta();
    const peer = ws.deserializeAttachment();
    if (!meta || meta.ended || !peer) return;

    let msg;
    try {
      const text = typeof rawMessage === "string" ? rawMessage : new TextDecoder().decode(rawMessage);
      msg = JSON.parse(text);
    } catch {
      return;
    }

    const now = Date.now();
    switch (msg.type) {
      case "ping": {
        ws.send(JSON.stringify({
          type: "pong",
          clientTimeMs: Number(msg.clientTimeMs) || now,
          serverTimeMs: now
        }));
        break;
      }

      case "chat": {
        const text = String(msg.text || "").trim().slice(0, 400);
        if (!text) return;
        this.broadcast({
          type: "chat",
          sender: peer.name,
          accentHex: peer.accentHex,
          text,
          serverTimeMs: now
        });
        break;
      }

      case "status": {
        peer.status = String(msg.status || "Synced").slice(0, 20);
        peer.driftSeconds = Number(msg.driftSeconds) || 0;
        ws.serializeAttachment(peer);
        this.broadcastMembers();
        break;
      }

      case "control": {
        const canControl = peer.isHost || meta.allow_anyone_control === 1;
        if (!canControl) {
          ws.send(JSON.stringify({
            type: "system",
            text: "Playback is locked to Host Only.",
            serverTimeMs: now
          }));
          return;
        }
        const pos = Math.max(0, Number(msg.positionSec) || 0);
        const paused = msg.action === "pause" ? 1 : (msg.action === "play" ? 0 : (msg.isPaused ? 1 : 0));
        const nextSeq = Number(meta.seq || 0) + 1;
        this.ctx.storage.sql.exec(
          "UPDATE room_meta SET position_sec = ?, is_paused = ?, state_ts_ms = ?, seq = ? WHERE id = 1",
          pos, paused, now, nextSeq
        );
        const updated = this.getMeta();
        this.broadcast(this.buildSyncSnapshot(updated, "sync", null, peer.name));
        break;
      }

      case "host_media": {
        if (!peer.isHost || !msg.media) return;
        const pos = Math.max(0, Number(msg.positionSec) || 0);
        const paused = msg.isPaused ? 1 : 0;
        const nextSeq = Number(meta.seq || 0) + 1;
        this.ctx.storage.sql.exec(
          "UPDATE room_meta SET media_json = ?, position_sec = ?, is_paused = ?, state_ts_ms = ?, seq = ? WHERE id = 1",
          JSON.stringify(msg.media), pos, paused, now, nextSeq
        );
        const updated = this.getMeta();
        this.broadcast(this.buildSyncSnapshot(updated, "sync", null, peer.name));
        this.broadcast({
          type: "system",
          text: `${peer.name} started: ${msg.media.title || "New Video"}`,
          serverTimeMs: now
        });
        break;
      }

      case "host_heartbeat": {
        if (!peer.isHost) return;
        const pos = Math.max(0, Number(msg.positionSec) || 0);
        const paused = msg.isPaused ? 1 : 0;
        this.ctx.storage.sql.exec(
          "UPDATE room_meta SET position_sec = ?, is_paused = ?, state_ts_ms = ? WHERE id = 1",
          pos, paused, now
        );
        const updated = this.getMeta();
        this.broadcast(this.buildSyncSnapshot(updated, "sync", null, peer.name));
        break;
      }

      case "end_room": {
        if (!peer.isHost) return;
        this.ctx.storage.sql.exec("UPDATE room_meta SET ended = 1 WHERE id = 1");
        this.broadcast({
          type: "system",
          text: `${peer.name} ended the Watch Party.`,
          serverTimeMs: now
        });
        for (const sock of this.ctx.getWebSockets()) {
          try { sock.close(1000, "Host ended Watch Party"); } catch {}
        }
        break;
      }
    }
  }

  async webSocketClose(ws) {
    const peer = ws.deserializeAttachment();
    if (peer && !peer.isHost) {
      this.broadcastMembers();
      this.broadcast({
        type: "system",
        text: `${peer.name} left the watch party`,
        serverTimeMs: Date.now()
      });
    } else if (peer && peer.isHost) {
      this.broadcastMembers();
    }
  }

  async webSocketError(ws) {
    try { ws.close(1011, "Socket error"); } catch {}
    this.broadcastMembers();
  }
}

export default {
  async fetch(request, env) {
    const url = new URL(request.url);
    const path = url.pathname;

    if (request.method === "OPTIONS") {
      return new Response(null, { status: 204, headers: corsHeaders() });
    }

    if (path === "/" || path === "/health") {
      return new Response("RTX IPTV Watch Party Relay OK", {
        status: 200,
        headers: { "Content-Type": "text/plain; charset=utf-8", ...corsHeaders() }
      });
    }

    // POST /api/rooms -> create a new internet Watch Party room
    if (path === "/api/rooms" && request.method === "POST") {
      let body = {};
      try { body = await request.json(); } catch {}
      const roomCode = generateCode(6);
      const stub = env.WATCH_PARTY_ROOM.getByName(roomCode);
      const initResp = await stub.fetch("https://room.internal/internal/create", {
        method: "POST",
        headers: { "Content-Type": "application/json" },
        body: JSON.stringify({
          roomCode,
          hostName: body.hostName || "Host",
          password: body.password || "",
          allowAnyoneControl: !!body.allowAnyoneControl
        })
      });
      const data = await initResp.json();
      const origin = url.origin;
      return Response.json({
        roomCode: data.roomCode,
        hostToken: data.hostToken,
        requiresPassword: data.requiresPassword,
        inviteUrl: `${origin}/join/${data.roomCode}`,
        baseHttpUrl: origin
      }, { headers: corsHeaders() });
    }

    // Extract roomCode from /join/{CODE}, /api/info/{CODE}, /api/auth?room={CODE}, or /ws?room={CODE}
    let roomCode = url.searchParams.get("room") || "";
    if (!roomCode) {
      const segs = path.split("/").filter(Boolean);
      if ((segs[0] === "join" || (segs[0] === "api" && segs[1] === "info")) && segs.length >= 2) {
        roomCode = segs[segs.length - 1];
      }
    }
    roomCode = roomCode.trim().toUpperCase();
    if (!roomCode) {
      return new Response("Missing room code", { status: 400 });
    }

    const stub = env.WATCH_PARTY_ROOM.getByName(roomCode);
    return stub.fetch(request);
  }
};

function renderJoinPage(meta, origin) {
  let mediaTitle = "Live Watch Party";
  if (meta.media_json) {
    try {
      const m = JSON.parse(meta.media_json);
      if (m?.title) mediaTitle = m.title;
    } catch {}
  }

  const safeTitle = escapeHtml(mediaTitle);
  const safeHost = escapeHtml(meta.host_name);
  const room = meta.room_code;
  const reqPw = meta.password.length > 0;
  const deepLink = `rtxiptv://join?endpoint=${encodeURIComponent(origin)}&room=${encodeURIComponent(room)}`;
  const inviteHttp = `${origin}/join/${room}`;
  const pwBadgeHtml = reqPw
    ? `<div class="lock-badge">🔒 Password Required</div>`
    : `<div class="lock-badge" style="color:#9AA4B2;border-color:#2A3040;">🔓 Open Room</div>`;

  return `<!DOCTYPE html>
<html lang="en">
<head>
<meta charset="utf-8"/>
<meta name="viewport" content="width=device-width, initial-scale=1, maximum-scale=1, viewport-fit=cover"/>
<meta name="apple-mobile-web-app-capable" content="yes"/>
<meta name="apple-mobile-web-app-status-bar-style" content="black-translucent"/>
<title>Watch Party — ${safeTitle}</title>
<meta property="og:title" content="🎬 Watch Party: ${safeTitle}"/>
<meta property="og:description" content="Hosted by ${safeHost} • Join on iPhone Safari, Android, or Windows PC!"/>
<meta property="og:type" content="website"/>
<meta name="theme-color" content="#76B900"/>
<style>
  :root { --bg:#0B0F14; --panel:#131922; --card:#1A222E; --border:#283244; --green:#76B900; --green2:#B4F03C; --text:#F1F5F9; --muted:#9AA4B2; --red:#EF4444; }
  * { box-sizing:border-box; -webkit-tap-highlight-color:transparent; }
  html, body { margin:0; padding:0; background:var(--bg); color:var(--text); font-family:-apple-system,BlinkMacSystemFont,Segoe UI,Roboto,sans-serif; height:100dvh; overflow:hidden; }
  #gate { height:100dvh; display:flex; align-items:center; justify-content:center; padding:18px; overflow-y:auto; }
  .card { background:var(--panel); border:1px solid var(--border); border-radius:16px; padding:26px 22px; max-width:440px; width:100%; box-shadow:0 20px 50px rgba(0,0,0,.6); }
  .top-row { display:flex; align-items:center; justify-content:space-between; gap:8px; margin-bottom:12px; flex-wrap:wrap; }
  .badge { display:inline-block; background:#203308; border:1px solid var(--green); color:var(--green2); padding:4px 10px; border-radius:99px; font-size:11px; font-weight:700; letter-spacing:.5px; }
  .lock-badge { display:inline-block; background:#1B2230; border:1px solid #F59E0B; color:#FBBF24; padding:4px 10px; border-radius:99px; font-size:11px; font-weight:700; }
  h1 { margin:0 0 6px; font-size:20px; line-height:1.25; }
  .sub { margin:0 0 18px; color:var(--muted); font-size:13.5px; }
  label { display:block; font-size:12px; color:var(--muted); margin:0 0 5px; font-weight:600; }
  input[type=text], input[type=password] { width:100%; background:var(--bg); border:1px solid var(--border); color:var(--text); border-radius:10px; padding:12px 13px; font-size:16px; outline:none; margin-bottom:12px; }
  input:focus { border-color:var(--green); }
  .btn { display:block; width:100%; border:0; border-radius:10px; padding:13px 16px; font-size:15px; font-weight:700; cursor:pointer; text-align:center; text-decoration:none; }
  .btn-primary { background:var(--green); color:#0A0D06; margin-bottom:10px; }
  .btn-secondary { background:var(--card); color:var(--text); border:1px solid var(--border); font-weight:600; font-size:13.5px; }
  .err { color:var(--red); font-size:13px; margin:-4px 0 10px; min-height:18px; }
  .hint { font-size:11.5px; color:var(--muted); text-align:center; margin-top:12px; word-break:break-all; }
  #app { display:none; height:100dvh; flex-direction:column; padding-bottom:env(safe-area-inset-bottom); }
  .video-wrap { position:relative; width:100%; background:#000; flex-shrink:0; aspect-ratio:16/9; max-height:46dvh; }
  video { width:100%; height:100%; background:#000; object-fit:contain; }
  .video-bar { display:flex; align-items:center; justify-content:space-between; gap:8px; padding:8px 12px; background:var(--panel); border-bottom:1px solid var(--border); }
  .v-title { font-size:13px; font-weight:700; white-space:nowrap; overflow:hidden; text-overflow:ellipsis; flex:1; }
  .sync-pill { font-size:11px; font-weight:700; color:var(--green2); background:#203308; border:1px solid var(--green); border-radius:99px; padding:3px 9px; white-space:nowrap; }
  .mini-btn { background:var(--card); color:var(--text); border:1px solid var(--border); border-radius:8px; padding:5px 9px; font-size:11.5px; font-weight:600; cursor:pointer; white-space:nowrap; }
  .members { display:flex; gap:6px; overflow-x:auto; padding:8px 12px; background:var(--panel); border-bottom:1px solid var(--border); flex-shrink:0; }
  .m-pill { background:var(--card); border:1px solid var(--border); border-radius:99px; padding:4px 10px; font-size:11.5px; white-space:nowrap; }
  .m-pill span { color:var(--green2); margin-left:4px; font-size:11px; }
  .chat-feed { flex:1; overflow-y:auto; padding:10px 12px; display:flex; flex-direction:column; gap:7px; -webkit-overflow-scrolling:touch; }
  .msg { font-size:13.5px; line-height:1.35; word-break:break-word; }
  .msg .ts { color:var(--muted); font-size:10.5px; margin-right:5px; }
  .msg .who { font-weight:700; margin-right:5px; }
  .msg.sys { color:var(--muted); font-style:italic; font-size:12px; }
  .reacts { display:flex; gap:6px; padding:6px 12px 2px; background:var(--panel); border-top:1px solid var(--border); }
  .react-btn { background:var(--card); border:1px solid var(--border); border-radius:8px; padding:5px 10px; font-size:15px; cursor:pointer; }
  .composer { display:flex; gap:8px; padding:6px 12px 10px; background:var(--panel); }
  .composer input { margin:0; padding:10px 12px; flex:1; font-size:16px; }
  .composer button { background:var(--green); color:#0A0D06; border:0; border-radius:10px; padding:0 16px; font-weight:700; font-size:14px; cursor:pointer; }
  @media (orientation:landscape) and (min-width:680px) {
    #app { flex-direction:row; }
    .left-pane { flex:1; display:flex; flex-direction:column; background:#000; min-width:0; }
    .video-wrap { flex:1; max-height:none; aspect-ratio:auto; }
    .right-pane { width:330px; display:flex; flex-direction:column; border-left:1px solid var(--border); background:var(--panel); }
  }
  @media not ((orientation:landscape) and (min-width:680px)) {
    .left-pane { display:contents; }
    .right-pane { display:contents; }
  }
</style>
</head>
<body>
  <div id="gate">
    <div class="card">
      <div class="top-row">
        <div class="badge">● RTX IPTV WATCH PARTY</div>
        ${pwBadgeHtml}
      </div>
      <h1>${safeTitle}</h1>
      <p class="sub">Hosted by <strong>${safeHost}</strong> • Synced video &amp; live chat.</p>
      <label for="nickInput">Your Nickname</label>
      <input id="nickInput" type="text" maxlength="24" placeholder="Enter your name" autocomplete="nickname"/>
      <div style="display:${reqPw ? "block" : "none"};">
        <label for="pwInput">Room Password</label>
        <input id="pwInput" type="password" placeholder="Enter password from Host" autocomplete="current-password"/>
      </div>
      <div id="gateErr" class="err"></div>
      <button id="webJoinBtn" class="btn btn-primary" type="button">▶ Watch in Browser (iPhone / Safari / Web)</button>
      <a class="btn btn-secondary" href="${deepLink}">Open in PC / Android App</a>
      <div class="hint">Room: <strong>${room}</strong> • ${escapeHtml(inviteHttp)}</div>
    </div>
  </div>
  <div id="app">
    <div class="left-pane">
      <div class="video-wrap"><video id="vid" playsinline webkit-playsinline controls autoplay></video></div>
      <div class="video-bar">
        <div class="v-title" id="mediaTitle">${safeTitle}</div>
        <div class="sync-pill" id="syncBadge">Connecting...</div>
        <button class="mini-btn" id="resyncBtn" type="button">🔄 Resync</button>
      </div>
    </div>
    <div class="right-pane">
      <div class="members" id="membersBar"></div>
      <div class="chat-feed" id="chatFeed"></div>
      <div class="reacts">
        <button class="react-btn" data-e="😂">😂</button>
        <button class="react-btn" data-e="🔥">🔥</button>
        <button class="react-btn" data-e="😮">😮</button>
        <button class="react-btn" data-e="👏">👏</button>
        <button class="react-btn" data-e="💀">💀</button>
      </div>
      <form class="composer" id="chatForm">
        <input id="chatInput" type="text" placeholder="Say something..." autocomplete="off"/>
        <button type="submit">Send</button>
      </form>
    </div>
  </div>
<script>
(function(){
  const ROOM = ${JSON.stringify(room)};
  const REQ_PW = ${reqPw ? "true" : "false"};
  const DEEP_LINK = ${JSON.stringify(deepLink)};
  const isIOS = /iPad|iPhone|iPod/.test(navigator.userAgent) || (navigator.platform === 'MacIntel' && navigator.maxTouchPoints > 1);
  const nickInput = document.getElementById('nickInput');
  const pwInput = document.getElementById('pwInput');
  const gateErr = document.getElementById('gateErr');
  const webJoinBtn = document.getElementById('webJoinBtn');
  const gate = document.getElementById('gate');
  const app = document.getElementById('app');
  const vid = document.getElementById('vid');
  const mediaTitleEl = document.getElementById('mediaTitle');
  const syncBadge = document.getElementById('syncBadge');
  const membersBar = document.getElementById('membersBar');
  const chatFeed = document.getElementById('chatFeed');
  const chatForm = document.getElementById('chatForm');
  const chatInput = document.getElementById('chatInput');
  const resyncBtn = document.getElementById('resyncBtn');
  nickInput.value = localStorage.getItem('rtx_wp_nick') || '';

  let ws = null, sessionToken = '', clockOffsetMs = 0, activeMediaKey = '', lastSyncMsg = null, pingTimer = null, statusTimer = null, lastDrift = 0;

  function addChat(who, text, color, isSys) {
    const d = document.createElement('div');
    d.className = 'msg' + (isSys ? ' sys' : '');
    const ts = new Date().toTimeString().slice(0, 5);
    if (isSys) { d.textContent = ts + '  ' + text; }
    else {
      const sTs = document.createElement('span'); sTs.className = 'ts'; sTs.textContent = ts;
      const sWho = document.createElement('span'); sWho.className = 'who'; sWho.style.color = color || '#B4F03C'; sWho.textContent = who;
      const sTxt = document.createElement('span'); sTxt.textContent = text;
      d.append(sTs, sWho, sTxt);
    }
    chatFeed.appendChild(d);
    while (chatFeed.children.length > 200) chatFeed.removeChild(chatFeed.firstChild);
    chatFeed.scrollTop = chatFeed.scrollHeight;
  }

  function renderMembers(list) {
    membersBar.innerHTML = '';
    (list || []).forEach(m => {
      const p = document.createElement('div');
      p.className = 'm-pill';
      p.textContent = m.isHost ? (m.name + ' 👑') : m.name;
      const b = document.createElement('span');
      if (m.status === 'Buffering') b.textContent = 'Buffering';
      else if (m.status === 'Paused') b.textContent = 'Paused';
      else if (m.isHost) b.textContent = 'Host';
      else if (Math.abs(m.driftSeconds || 0) >= 0.3) b.textContent = (m.driftSeconds >= 0 ? '+' : '') + m.driftSeconds.toFixed(1) + 's';
      else b.textContent = 'Synced';
      p.appendChild(b);
      membersBar.appendChild(p);
    });
  }

  function computeTargetPos(msg) {
    if (!msg) return 0;
    if (msg.isPaused) return Math.max(0, msg.positionSec || 0);
    const estServerNow = Date.now() + clockOffsetMs;
    const ageSec = Math.max(-2, Math.min(15, (estServerNow - (msg.serverTimeMs || estServerNow)) / 1000));
    return Math.max(0, (msg.positionSec || 0) + ageSec);
  }

  function loadMedia(media, startPos) {
    if (!media) return;
    mediaTitleEl.textContent = media.title || 'Watch Party';
    // Prefer Safari-compatible HLS URL (e.g. Jellyfin main.m3u8) when provided, else direct stream URL
    const src = media.webHlsPath || media.fallbackProxyPath || media.url || '';
    if (!src) {
      addChat('', 'Waiting for Host to pick a video...', null, true);
      return;
    }
    vid.src = src;
    vid.load();
    vid.onloadedmetadata = () => {
      if (startPos > 1 && isFinite(vid.duration)) {
        try { vid.currentTime = Math.min(startPos, Math.max(0, vid.duration - 1)); } catch {}
      }
      if (!lastSyncMsg || !lastSyncMsg.isPaused) vid.play().catch(() => { syncBadge.textContent = 'Tap Play ▶'; });
    };
  }

  function applySync(msg, forceSeek) {
    lastSyncMsg = msg;
    const target = computeTargetPos(msg);
    if (msg.media && msg.media.mediaKey && msg.media.mediaKey !== activeMediaKey) {
      activeMediaKey = msg.media.mediaKey;
      loadMedia(msg.media, target);
      return;
    }
    if (msg.isPaused) {
      if (!vid.paused) vid.pause();
      vid.playbackRate = 1.0;
      syncBadge.textContent = '⏸ Host Paused';
      return;
    }
    if (vid.paused) vid.play().catch(() => { syncBadge.textContent = 'Tap Play ▶'; });
    const drift = (vid.currentTime || 0) - target;
    lastDrift = drift;
    if (forceSeek || Math.abs(drift) > 2.5) {
      vid.playbackRate = 1.0;
      if (isFinite(vid.duration) && target < vid.duration) { try { vid.currentTime = target; } catch {} }
      syncBadge.textContent = 'Synced';
    } else if (Math.abs(drift) >= 0.25) {
      const delta = Math.max(-0.06, Math.min(0.06, -drift * 0.06));
      vid.playbackRate = +(1.0 + delta).toFixed(3);
      syncBadge.textContent = (drift >= 0 ? '+' : '') + drift.toFixed(1) + 's';
    } else {
      vid.playbackRate = 1.0;
      syncBadge.textContent = 'Synced';
    }
  }

  function connectWs(nick) {
    const proto = window.location.protocol === 'https:' ? 'wss:' : 'ws:';
    const wsUrl = proto + '//' + window.location.host + '/ws?room=' + encodeURIComponent(ROOM) + '&name=' + encodeURIComponent(nick) + (sessionToken ? '&st=' + encodeURIComponent(sessionToken) : '');
    ws = new WebSocket(wsUrl);
    ws.onopen = () => {
      syncBadge.textContent = 'Connected';
      ws.send(JSON.stringify({ type: 'ping', clientTimeMs: Date.now() }));
      pingTimer = setInterval(() => { if (ws && ws.readyState === 1) ws.send(JSON.stringify({ type: 'ping', clientTimeMs: Date.now() })); }, 15000);
      statusTimer = setInterval(() => {
        if (ws && ws.readyState === 1) {
          const st = vid.readyState < 3 ? 'Buffering' : (vid.paused ? 'Paused' : 'Synced');
          ws.send(JSON.stringify({ type: 'status', status: st, driftSeconds: lastDrift }));
        }
      }, 2500);
    };
    ws.onmessage = ev => {
      let msg; try { msg = JSON.parse(ev.data); } catch { return; }
      if (msg.type === 'pong') {
        const rtt = Math.max(0, Date.now() - msg.clientTimeMs);
        clockOffsetMs = msg.serverTimeMs - (msg.clientTimeMs + rtt / 2);
      } else if (msg.type === 'welcome' || msg.type === 'sync') applySync(msg, false);
      else if (msg.type === 'members') renderMembers(msg.members);
      else if (msg.type === 'chat') addChat(msg.sender || 'Friend', msg.text || '', msg.accentHex, false);
      else if (msg.type === 'system' && msg.text) addChat('', msg.text, null, true);
    };
    ws.onclose = () => {
      clearInterval(pingTimer); clearInterval(statusTimer);
      syncBadge.textContent = 'Disconnected';
      addChat('', 'Disconnected. Refresh page to reconnect.', null, true);
    };
  }

  webJoinBtn.addEventListener('click', async () => {
    gateErr.textContent = '';
    const nick = (nickInput.value || '').trim() || (isIOS ? 'iPhone' : 'Web Guest');
    const pw = (pwInput.value || '').trim();
    if (REQ_PW && !pw) { gateErr.textContent = 'Please enter the room password from your host.'; pwInput.focus(); return; }
    webJoinBtn.disabled = true;
    webJoinBtn.textContent = 'Verifying...';
    try {
      const r = await fetch('/api/auth?room=' + encodeURIComponent(ROOM), {
        method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify({ password: pw })
      });
      const data = await r.json();
      if (!r.ok || !data.ok) {
        gateErr.textContent = data.error || 'Incorrect room password.';
        webJoinBtn.disabled = false;
        webJoinBtn.textContent = '▶ Watch in Browser (iPhone / Safari / Web)';
        return;
      }
      sessionToken = data.sessionToken || '';
      localStorage.setItem('rtx_wp_nick', nick);
      try { vid.play().catch(() => {}); } catch {}
      gate.style.display = 'none';
      app.style.display = 'flex';
      addChat('', 'Joined Watch Party ' + ROOM + ' as ' + nick, null, true);
      connectWs(nick);
    } catch {
      gateErr.textContent = 'Could not reach Watch Party relay.';
      webJoinBtn.disabled = false;
      webJoinBtn.textContent = '▶ Watch in Browser (iPhone / Safari / Web)';
    }
  });
  pwInput.addEventListener('keydown', e => { if (e.key === 'Enter') webJoinBtn.click(); });
  nickInput.addEventListener('keydown', e => { if (e.key === 'Enter') (REQ_PW ? pwInput.focus() : webJoinBtn.click()); });
  resyncBtn.addEventListener('click', () => { if (lastSyncMsg) applySync(lastSyncMsg, true); });
  chatForm.addEventListener('submit', e => {
    e.preventDefault();
    const txt = (chatInput.value || '').trim();
    if (!txt || !ws || ws.readyState !== 1) return;
    chatInput.value = '';
    ws.send(JSON.stringify({ type: 'chat', text: txt }));
  });
  document.querySelectorAll('.react-btn').forEach(btn => {
    btn.addEventListener('click', () => { if (ws && ws.readyState === 1) ws.send(JSON.stringify({ type: 'chat', text: btn.dataset.e })); });
  });
  if (!isIOS && !REQ_PW) setTimeout(() => { window.location.href = DEEP_LINK; }, 350);
})();
</script>
</body>
</html>`;
}
