package com.rtxiptv.lite.party

import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.Job
import kotlinx.coroutines.SupervisorJob
import kotlinx.coroutines.delay
import kotlinx.coroutines.flow.MutableSharedFlow
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.SharedFlow
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.flow.asSharedFlow
import kotlinx.coroutines.flow.asStateFlow
import kotlinx.coroutines.isActive
import kotlinx.coroutines.launch
import kotlinx.coroutines.withContext
import kotlinx.serialization.encodeToString
import kotlinx.serialization.json.Json
import kotlinx.serialization.json.contentOrNull
import kotlinx.serialization.json.jsonObject
import kotlinx.serialization.json.jsonPrimitive
import okhttp3.MediaType.Companion.toMediaType
import okhttp3.OkHttpClient
import okhttp3.Request
import okhttp3.RequestBody.Companion.toRequestBody
import okhttp3.Response
import okhttp3.WebSocket
import okhttp3.WebSocketListener
import java.net.URI
import java.net.URLDecoder
import java.net.URLEncoder
import java.text.SimpleDateFormat
import java.util.Date
import java.util.Locale
import java.util.concurrent.TimeUnit
import kotlin.math.abs

enum class PartyConnectionState {
    DISCONNECTED,
    CONNECTING,
    CONNECTED
}

data class PartyRoomState(
    val connectionState: PartyConnectionState = PartyConnectionState.DISCONNECTED,
    val isHost: Boolean = false,
    val baseHttpUrl: String = "",
    val roomCode: String = "",
    val inviteUrl: String = "",
    val roomPassword: String = "",
    val memberId: String = "",
    val allowAnyoneControl: Boolean = false,
    val rttMs: Long = 0,
    val clockOffsetMs: Long = 0,
    val members: List<PartyMemberInfo> = emptyList(),
    val chatMessages: List<ChatMessageItem> = emptyList(),
    val activeMedia: WatchPartyMedia? = null,
    val lastError: String? = null,
    val requiresPasswordAuth: Boolean = false
)

/**
 * WebSocket Watch Party guest client compatible with Windows PC WatchPartyServer.cs.
 */
class WatchPartyClient {
    companion object {
        val json = Json {
            ignoreUnknownKeys = true
            encodeDefaults = false
            explicitNulls = false
        }

        fun parseInviteLink(rawInput: String): ParsedPartyInvite? {
            val s = rawInput.trim()
            if (s.isBlank()) return null

            return runCatching {
                val uri = URI(s)
                if (uri.scheme.equals("rtxiptv", ignoreCase = true)) {
                    val queryMap = parseQuery(uri.rawQuery)
                    val ep = queryMap["endpoint"]?.trimEnd('/') ?: return null
                    val room = queryMap["room"]?.trim() ?: return null
                    if (ep.isBlank() || room.isBlank()) return null
                    return ParsedPartyInvite(ep, room.uppercase(Locale.US))
                }

                if (uri.scheme.equals("http", ignoreCase = true) ||
                    uri.scheme.equals("https", ignoreCase = true)
                ) {
                    val segments = (uri.path ?: "").split('/').filter { it.isNotBlank() }
                    val joinIdx = segments.indexOfFirst { it.equals("join", ignoreCase = true) }
                    if (joinIdx >= 0 && joinIdx + 1 < segments.size) {
                        val room = segments[joinIdx + 1].trim().uppercase(Locale.US)
                        val portPart = if (uri.port > 0 &&
                            !((uri.scheme == "http" && uri.port == 80) || (uri.scheme == "https" && uri.port == 443))
                        ) ":${uri.port}" else ""
                        val root = "${uri.scheme}://${uri.host}$portPart"
                        return ParsedPartyInvite(root, room)
                    }
                }
                null
            }.getOrNull()
        }

        private fun parseQuery(rawQuery: String?): Map<String, String> {
            if (rawQuery.isNullOrBlank()) return emptyMap()
            return rawQuery.split('&').mapNotNull { pair ->
                val idx = pair.indexOf('=')
                if (idx <= 0) null
                else {
                    val k = URLDecoder.decode(pair.substring(0, idx), "UTF-8")
                    val v = URLDecoder.decode(pair.substring(idx + 1), "UTF-8")
                    k to v
                }
            }.toMap()
        }

        /**
         * 3-Tier Smooth Drift Correction matching PC WatchPartyClient.cs:
         *  - |drift| < 0.18s: 1.0x speed (untouched)
         *  - 0.18s <= |drift| <= 2.5s: smooth speed ramp (0.94x - 1.06x)
         *  - |drift| > 2.5s: crisp hard seek
         */
        fun computeDriftCorrection(
            serverPositionSec: Double,
            serverTimeMs: Long,
            serverPaused: Boolean,
            localPositionSec: Double,
            clockOffsetMs: Long,
            nowMs: Long = System.currentTimeMillis()
        ): Pair<Double, SyncCorrection> {
            val estimatedServerNowMs = nowMs + clockOffsetMs
            val elapsedSec = if (serverPaused || serverTimeMs <= 0L) 0.0
            else ((estimatedServerNowMs - serverTimeMs) / 1000.0).coerceIn(-2.0, 15.0)
            val targetPos = (serverPositionSec + elapsedSec).coerceAtLeast(0.0)
            val drift = localPositionSec - targetPos // + means local is ahead, - means local is behind

            val correction = when {
                serverPaused -> {
                    if (abs(drift) > 0.35) SyncCorrection.HardSeek(targetPos)
                    else SyncCorrection.None
                }
                abs(drift) > 2.5 -> SyncCorrection.HardSeek(targetPos)
                abs(drift) >= 0.18 -> {
                    // Ahead -> slow down slightly; behind -> speed up slightly
                    val delta = (-drift * 0.06).coerceIn(-0.06, 0.06)
                    val speed = (1.0 + delta).coerceIn(0.94, 1.06)
                    SyncCorrection.AdjustSpeed(speed)
                }
                else -> SyncCorrection.AdjustSpeed(1.0)
            }
            return drift to correction
        }
    }

    private val scope = CoroutineScope(SupervisorJob() + Dispatchers.IO)
    private val httpClient = OkHttpClient.Builder()
        .connectTimeout(12, TimeUnit.SECONDS)
        .readTimeout(0, TimeUnit.MILLISECONDS) // WebSocket stays open indefinitely
        .pingInterval(20, TimeUnit.SECONDS)
        .build()

    private val _roomState = MutableStateFlow(PartyRoomState())
    val roomState: StateFlow<PartyRoomState> = _roomState.asStateFlow()

    private val _syncEvents = MutableSharedFlow<PartyWireMessage>(extraBufferCapacity = 32)
    val syncEvents: SharedFlow<PartyWireMessage> = _syncEvents.asSharedFlow()

    private val _toastMessages = MutableSharedFlow<ChatMessageItem>(extraBufferCapacity = 16)
    val toastMessages: SharedFlow<ChatMessageItem> = _toastMessages.asSharedFlow()

    private var socket: WebSocket? = null
    private var pingJob: Job? = null
    private var reconnectJob: Job? = null
    private var desiredInvite: ParsedPartyInvite? = null
    private var desiredNickname: String = "Android"
    private var desiredPassword: String = ""
    private var desiredHostToken: String = ""
    private var manualDisconnect = false

    suspend fun createAndHostRoom(
        relayBaseUrl: String,
        hostNickname: String,
        roomPassword: String,
        allowAnyoneControl: Boolean
    ): Result<String> = withContext(Dispatchers.IO) {
        runCatching {
            val base = relayBaseUrl.trim().trimEnd('/')
            require(base.startsWith("http://", true) || base.startsWith("https://", true)) {
                "Relay URL must start with https://"
            }
            val nick = hostNickname.trim().ifBlank { "Host" }
            val pw = roomPassword.trim()
            val escapedNick = nick.replace("\\", "\\\\").replace("\"", "\\\"")
            val escapedPw = pw.replace("\\", "\\\\").replace("\"", "\\\"")
            val bodyJson = """{"hostName":"$escapedNick","password":"$escapedPw","allowAnyoneControl":$allowAnyoneControl}"""

            val req = Request.Builder()
                .url("$base/api/rooms")
                .header("User-Agent", "RtxIptvLite-Android/1.2")
                .post(bodyJson.toRequestBody("application/json; charset=utf-8".toMediaType()))
                .build()

            val respBody = httpClient.newCall(req).execute().use { resp ->
                val raw = resp.body?.string().orEmpty()
                if (!resp.isSuccessful) error("Relay HTTP ${resp.code}: ${raw.take(120)}")
                raw
            }
            val obj = json.parseToJsonElement(respBody).jsonObject
            val roomCode = obj["roomCode"]?.jsonPrimitive?.contentOrNull ?: error("Missing roomCode")
            val hostToken = obj["hostToken"]?.jsonPrimitive?.contentOrNull ?: error("Missing hostToken")
            val inviteUrl = obj["inviteUrl"]?.jsonPrimitive?.contentOrNull ?: "$base/join/$roomCode"

            manualDisconnect = false
            desiredInvite = ParsedPartyInvite(base, roomCode)
            desiredNickname = nick
            desiredPassword = pw
            desiredHostToken = hostToken
            reconnectJob?.cancel()

            _roomState.value = PartyRoomState(
                connectionState = PartyConnectionState.CONNECTING,
                isHost = true,
                baseHttpUrl = base,
                roomCode = roomCode,
                inviteUrl = inviteUrl,
                roomPassword = pw,
                allowAnyoneControl = allowAnyoneControl
            )

            openSocket(ParsedPartyInvite(base, roomCode), nick, pw, hostToken, clearChat = true)
            inviteUrl
        }
    }

    fun connect(invite: ParsedPartyInvite, nickname: String, password: String = "") {
        manualDisconnect = false
        desiredInvite = invite
        desiredNickname = nickname.ifBlank { "Android" }
        desiredPassword = password.trim()
        desiredHostToken = ""
        reconnectJob?.cancel()
        openSocket(invite, desiredNickname, desiredPassword, "", clearChat = true)
    }

    private fun openSocket(
        invite: ParsedPartyInvite,
        nickname: String,
        password: String,
        hostToken: String,
        clearChat: Boolean
    ) {
        socket?.close(1000, "Reconnecting")
        socket = null
        pingJob?.cancel()

        val wsRoot = when {
            invite.baseHttpUrl.startsWith("https://", ignoreCase = true) ->
                "wss://" + invite.baseHttpUrl.removePrefix("https://")
            invite.baseHttpUrl.startsWith("http://", ignoreCase = true) ->
                "ws://" + invite.baseHttpUrl.removePrefix("http://")
            else -> "wss://${invite.baseHttpUrl}"
        }.trimEnd('/')

        val encodedRoom = URLEncoder.encode(invite.roomCode, "UTF-8")
        val encodedName = URLEncoder.encode(nickname, "UTF-8")
        val authPart = when {
            hostToken.isNotEmpty() -> "&hostToken=${URLEncoder.encode(hostToken, "UTF-8")}"
            password.isNotEmpty() -> "&pw=${URLEncoder.encode(password, "UTF-8")}"
            else -> ""
        }
        val wsUrl = "$wsRoot/ws?room=$encodedRoom&name=$encodedName$authPart"

        _roomState.value = _roomState.value.copy(
            connectionState = PartyConnectionState.CONNECTING,
            isHost = hostToken.isNotEmpty(),
            baseHttpUrl = invite.baseHttpUrl.trimEnd('/'),
            roomCode = invite.roomCode,
            inviteUrl = "${invite.baseHttpUrl.trimEnd('/')}/join/${invite.roomCode}",
            roomPassword = password,
            chatMessages = if (clearChat) emptyList() else _roomState.value.chatMessages,
            lastError = null,
            requiresPasswordAuth = false
        )
        appendSystem(
            if (hostToken.isNotEmpty()) "Hosting Watch Party ${invite.roomCode}..."
            else "Connecting to room ${invite.roomCode}..."
        )

        val request = Request.Builder()
            .url(wsUrl)
            .header("User-Agent", "RtxIptvLite-Android/1.2")
            .build()

        socket = httpClient.newWebSocket(request, object : WebSocketListener() {
            override fun onOpen(webSocket: WebSocket, response: Response) {
                _roomState.value = _roomState.value.copy(
                    connectionState = PartyConnectionState.CONNECTED,
                    lastError = null,
                    requiresPasswordAuth = false
                )
                startPingLoop()
            }

            override fun onMessage(webSocket: WebSocket, text: String) {
                val msg = runCatching { json.decodeFromString<PartyWireMessage>(text) }.getOrNull() ?: return
                handleIncoming(msg)
            }

            override fun onClosing(webSocket: WebSocket, code: Int, reason: String) {
                webSocket.close(1000, null)
            }

            override fun onClosed(webSocket: WebSocket, code: Int, reason: String) {
                handleDisconnect(reason.ifBlank { "Connection closed ($code)" }, isAuthError = false)
            }

            override fun onFailure(webSocket: WebSocket, t: Throwable, response: Response?) {
                val isAuth = response?.code == 401
                val msg = if (isAuth) "Room password required or incorrect." else (t.message ?: "Network error")
                handleDisconnect(msg, isAuthError = isAuth)
            }
        })
    }

    private fun handleIncoming(msg: PartyWireMessage) {
        when (msg.type) {
            "pong" -> {
                val now = System.currentTimeMillis()
                val rtt = (now - msg.clientTimeMs).coerceAtLeast(0L)
                val offset = msg.serverTimeMs - (msg.clientTimeMs + rtt / 2L)
                _roomState.value = _roomState.value.copy(rttMs = rtt, clockOffsetMs = offset)
            }
            "welcome" -> {
                _roomState.value = _roomState.value.copy(
                    connectionState = PartyConnectionState.CONNECTED,
                    memberId = msg.memberId ?: _roomState.value.memberId,
                    roomCode = msg.roomCode ?: _roomState.value.roomCode,
                    allowAnyoneControl = msg.allowAnyoneControl,
                    activeMedia = msg.media ?: _roomState.value.activeMedia
                )
                appendSystem("Joined Watch Party ${msg.roomCode ?: _roomState.value.roomCode}!")
                _syncEvents.tryEmit(msg)
            }
            "sync" -> {
                _roomState.value = _roomState.value.copy(
                    allowAnyoneControl = msg.allowAnyoneControl,
                    activeMedia = msg.media ?: _roomState.value.activeMedia
                )
                _syncEvents.tryEmit(msg)
            }
            "members" -> {
                _roomState.value = _roomState.value.copy(
                    members = msg.members ?: emptyList()
                )
            }
            "chat" -> {
                val item = ChatMessageItem(
                    timestamp = nowTimeLabel(),
                    sender = msg.sender ?: "Guest",
                    text = msg.text ?: "",
                    accentHex = msg.accentHex ?: "#60A5FA",
                    isSystem = false
                )
                appendChat(item)
                _toastMessages.tryEmit(item)
            }
            "system" -> {
                if (!msg.text.isNullOrBlank()) {
                    appendSystem(msg.text)
                }
            }
            "error" -> {
                val err = msg.text ?: "Room error"
                appendSystem("Error: $err")
                _roomState.value = _roomState.value.copy(lastError = err)
            }
        }
    }

    private fun handleDisconnect(reason: String, isAuthError: Boolean = false) {
        pingJob?.cancel()
        if (manualDisconnect) return

        _roomState.value = _roomState.value.copy(
            connectionState = PartyConnectionState.DISCONNECTED,
            lastError = reason,
            requiresPasswordAuth = isAuthError
        )
        if (isAuthError) {
            appendSystem("Password required — enter the Host's room password to join.")
            return
        }

        appendSystem("Disconnected ($reason). Reconnecting in 4s...")

        val invite = desiredInvite ?: return
        reconnectJob?.cancel()
        reconnectJob = scope.launch {
            delay(4000)
            if (!manualDisconnect && isActive) {
                openSocket(invite, desiredNickname, desiredPassword, desiredHostToken, clearChat = false)
            }
        }
    }

    fun retryWithPassword(password: String) {
        val invite = desiredInvite ?: return
        desiredPassword = password.trim()
        openSocket(invite, desiredNickname, desiredPassword, "", clearChat = false)
    }

    private fun startPingLoop() {
        pingJob?.cancel()
        pingJob = scope.launch {
            while (isActive) {
                sendWire(PartyWireMessage(type = "ping", clientTimeMs = System.currentTimeMillis()))
                delay(15_000)
            }
        }
    }

    fun sendChat(text: String) {
        val trimmed = text.trim()
        if (trimmed.isEmpty()) return
        sendWire(PartyWireMessage(type = "chat", text = trimmed))
    }

    fun sendStatus(status: String, driftSeconds: Double) {
        sendWire(PartyWireMessage(type = "status", status = status, driftSeconds = driftSeconds))
    }

    fun sendControl(action: String, positionSec: Double, isPaused: Boolean) {
        if (!_roomState.value.isHost && !_roomState.value.allowAnyoneControl) return
        sendWire(
            PartyWireMessage(
                type = "control",
                action = action,
                positionSec = positionSec,
                isPaused = isPaused
            )
        )
    }

    fun publishHostMedia(media: WatchPartyMedia, positionSec: Double, isPaused: Boolean) {
        if (!_roomState.value.isHost) return
        _roomState.value = _roomState.value.copy(activeMedia = media)
        sendWire(
            PartyWireMessage(
                type = "host_media",
                media = media,
                positionSec = positionSec,
                isPaused = isPaused
            )
        )
    }

    fun sendHostHeartbeat(positionSec: Double, isPaused: Boolean) {
        if (!_roomState.value.isHost) return
        sendWire(
            PartyWireMessage(
                type = "host_heartbeat",
                positionSec = positionSec,
                isPaused = isPaused
            )
        )
    }

    fun endHostedRoom() {
        if (_roomState.value.isHost) {
            sendWire(PartyWireMessage(type = "end_room"))
        }
        disconnect()
    }

    fun resolveRelativeHostUrl(relativeOrAbsolute: String): String {
        if (relativeOrAbsolute.startsWith("http://", ignoreCase = true) ||
            relativeOrAbsolute.startsWith("https://", ignoreCase = true)
        ) {
            return relativeOrAbsolute
        }
        val base = _roomState.value.baseHttpUrl.trimEnd('/')
        val path = if (relativeOrAbsolute.startsWith("/")) relativeOrAbsolute else "/$relativeOrAbsolute"
        var full = "$base$path"
        if (desiredPassword.isNotEmpty()) {
            val sep = if (full.contains("?")) "&" else "?"
            full += "${sep}pw=${URLEncoder.encode(desiredPassword, "UTF-8")}"
        }
        return full
    }

    private fun sendWire(msg: PartyWireMessage) {
        val raw = runCatching { json.encodeToString(msg) }.getOrNull() ?: return
        socket?.send(raw)
    }

    private fun appendSystem(text: String) {
        appendChat(
            ChatMessageItem(
                timestamp = nowTimeLabel(),
                sender = "",
                text = text,
                isSystem = true
            )
        )
    }

    private fun appendChat(item: ChatMessageItem) {
        val next = (_roomState.value.chatMessages + item).takeLast(200)
        _roomState.value = _roomState.value.copy(chatMessages = next)
    }

    private fun nowTimeLabel(): String =
        SimpleDateFormat("HH:mm", Locale.getDefault()).format(Date())

    fun disconnect() {
        manualDisconnect = true
        reconnectJob?.cancel()
        pingJob?.cancel()
        socket?.close(1000, "User left")
        socket = null
        desiredInvite = null
        desiredHostToken = ""
        _roomState.value = PartyRoomState()
    }
}
