package com.rtxiptv.lite

import android.content.ClipData
import android.content.ClipboardManager
import android.content.Context
import android.content.Intent
import android.content.pm.ActivityInfo
import android.net.Uri
import android.os.Build
import android.os.Bundle
import android.widget.Toast
import com.rtxiptv.lite.party.WatchPartyHostService
import com.rtxiptv.lite.party.WatchPartyMedia
import java.util.UUID
import androidx.activity.ComponentActivity
import androidx.activity.compose.BackHandler
import androidx.activity.compose.setContent
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.Spacer
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.height
import androidx.compose.material3.AlertDialog
import androidx.compose.material3.LinearProgressIndicator
import androidx.compose.material3.OutlinedTextField
import androidx.compose.material3.Text
import androidx.compose.material3.TextButton
import androidx.compose.ui.text.input.PasswordVisualTransformation
import androidx.compose.runtime.LaunchedEffect
import androidx.compose.runtime.collectAsState
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableFloatStateOf
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.rememberCoroutineScope
import androidx.compose.runtime.setValue
import androidx.compose.ui.Modifier
import androidx.compose.ui.unit.dp
import androidx.core.view.WindowCompat
import androidx.core.view.WindowInsetsCompat
import androidx.core.view.WindowInsetsControllerCompat
import androidx.lifecycle.lifecycleScope
import com.rtxiptv.lite.data.AppPreferences
import com.rtxiptv.lite.data.UserSettings
import com.rtxiptv.lite.engine.MpvPlayerEngine
import com.rtxiptv.lite.jellyfin.JellyfinApiClient
import com.rtxiptv.lite.party.ChatMessageItem
import com.rtxiptv.lite.party.PartyConnectionState
import com.rtxiptv.lite.party.PartyWireMessage
import com.rtxiptv.lite.party.SyncCorrection
import com.rtxiptv.lite.party.WatchPartyClient
import com.rtxiptv.lite.ui.HomeScreen
import com.rtxiptv.lite.ui.PlayerScreen
import com.rtxiptv.lite.ui.theme.NvidiaGreen
import com.rtxiptv.lite.ui.theme.RtxIptvTheme
import com.rtxiptv.lite.updater.AndroidUpdateInfo
import com.rtxiptv.lite.updater.AppUpdater
import kotlinx.coroutines.delay
import kotlinx.coroutines.flow.first
import kotlinx.coroutines.launch

class MainActivity : ComponentActivity() {

    private lateinit var prefs: AppPreferences
    private lateinit var engine: MpvPlayerEngine
    private val partyClient = WatchPartyClient()
    private val jellyfinClient = JellyfinApiClient()

    private val inPlayerScreen = mutableStateOf(false)
    private val isWatchPartyMode = mutableStateOf(false)
    private val pendingDeepLink = mutableStateOf<String?>(null)

    private var lastLoadedPartyMediaKey: String? = null
    private var lastReportedDrift: Double = 0.0

    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        prefs = AppPreferences(applicationContext)
        engine = MpvPlayerEngine(applicationContext)

        extractDeepLink(intent)

        lifecycleScope.launch {
            val initial = prefs.settingsFlow.first()
            engine.initialize(
                smoothMotion60fps = initial.smoothMotion60fps,
                upscalerMode = initial.upscalerMode,
                autoHdrEnabled = initial.autoHdrEnabled
            )
        }

        setContent {
            RtxIptvTheme {
                val scope = rememberCoroutineScope()
                val settings by prefs.settingsFlow.collectAsState(initial = UserSettings())
                val playerState by engine.state.collectAsState()
                val partyState by partyClient.roomState.collectAsState()

                var latestToast by remember { mutableStateOf<ChatMessageItem?>(null) }
                var pendingUpdate by remember { mutableStateOf<AndroidUpdateInfo?>(null) }
                var isCheckingUpdate by remember { mutableStateOf(false) }
                var updateStatusMsg by remember { mutableStateOf("") }
                var isDownloadingUpdate by remember { mutableStateOf(false) }
                var downloadProgress by remember { mutableFloatStateOf(0f) }
                var isStartingHost by remember { mutableStateOf(false) }

                fun copyToClipboard(text: String, toastMsg: String = "Discord invite link copied!") {
                    val cm = getSystemService(Context.CLIPBOARD_SERVICE) as? ClipboardManager
                    cm?.setPrimaryClip(ClipData.newPlainText("Watch Party Link", text))
                    Toast.makeText(this@MainActivity, toastMsg, Toast.LENGTH_SHORT).show()
                }

                // Update Android HDR window mode dynamically
                LaunchedEffect(inPlayerScreen.value, playerState.wantsHdrWindow) {
                    applyWindowColorMode(inPlayerScreen.value && playerState.wantsHdrWindow)
                    applyImmersiveSystemBars(inPlayerScreen.value)
                }

                // Auto-join deep link if launched from Discord / rtxiptv://join
                LaunchedEffect(pendingDeepLink.value, settings.nickname) {
                    val raw = pendingDeepLink.value ?: return@LaunchedEffect
                    pendingDeepLink.value = null
                    val parsed = WatchPartyClient.parseInviteLink(raw)
                    if (parsed != null) {
                        prefs.recordPartyLink(raw)
                        lastLoadedPartyMediaKey = null
                        isWatchPartyMode.value = true
                        inPlayerScreen.value = true
                        partyClient.connect(parsed, settings.nickname)
                    } else {
                        Toast.makeText(this@MainActivity, "Invalid Watch Party invite link", Toast.LENGTH_SHORT).show()
                    }
                }

                // Non-blocking startup OTA update check when GitHub repo is configured
                LaunchedEffect(settings.effectiveUpdateRepo) {
                    val repo = settings.effectiveUpdateRepo
                    if (repo.isNotBlank() && pendingUpdate == null) {
                        runCatching { AppUpdater.checkForUpdate(repo) }
                            .onSuccess { info ->
                                if (info.isUpdateAvailable) {
                                    pendingUpdate = info
                                    updateStatusMsg = "Update v${info.latestVersion} available!"
                                } else {
                                    updateStatusMsg = "Up to date (v${info.currentVersion})."
                                }
                            }
                    }
                }

                // Handle Watch Party sync messages -> libmpv
                LaunchedEffect(Unit) {
                    partyClient.syncEvents.collect { msg ->
                        handlePartySync(msg, settings)
                    }
                }

                // Handle Fullscreen Chat Toasts
                LaunchedEffect(settings.fullscreenChatToasts) {
                    partyClient.toastMessages.collect { item ->
                        if (settings.fullscreenChatToasts) {
                            latestToast = item
                            delay(4200)
                            if (latestToast == item) latestToast = null
                        }
                    }
                }

                // Periodic member status (guest) OR authoritative host heartbeat (host)
                LaunchedEffect(isWatchPartyMode.value, partyState.connectionState, partyState.isHost) {
                    while (partyState.connectionState == PartyConnectionState.CONNECTED) {
                        val st = engine.state.value
                        if (partyState.isHost) {
                            if (inPlayerScreen.value && st.title.isNotBlank()) {
                                partyClient.sendHostHeartbeat(st.positionSec, st.isPaused)
                            }
                            delay(4000)
                        } else if (isWatchPartyMode.value) {
                            val statusStr = when {
                                st.isBuffering -> "Buffering"
                                st.isPaused -> "Paused"
                                else -> "Synced"
                            }
                            partyClient.sendStatus(statusStr, lastReportedDrift)
                            delay(2500)
                        } else {
                            delay(2500)
                        }
                    }
                }

                fun leavePlayer() {
                    if (partyClient.roomState.value.isHost) {
                        // Keep hosted room alive so Host can pick another Jellyfin movie/episode or IPTV stream!
                        inPlayerScreen.value = false
                        return
                    }
                    if (isWatchPartyMode.value) {
                        partyClient.disconnect()
                        isWatchPartyMode.value = false
                    }
                    lastLoadedPartyMediaKey = null
                    engine.stopPlayback()
                    inPlayerScreen.value = false
                }

                fun endHostedParty() {
                    WatchPartyHostService.stop(this@MainActivity)
                    partyClient.endHostedRoom()
                    isWatchPartyMode.value = false
                    lastLoadedPartyMediaKey = null
                    engine.stopPlayback()
                    inPlayerScreen.value = false
                    Toast.makeText(this@MainActivity, "Watch Party ended", Toast.LENGTH_SHORT).show()
                }

                BackHandler(enabled = inPlayerScreen.value) {
                    leavePlayer()
                }

                if (inPlayerScreen.value) {
                    PlayerScreen(
                        engine = engine,
                        playerState = playerState,
                        partyState = partyState,
                        isWatchPartyMode = isWatchPartyMode.value,
                        latestToast = latestToast,
                        onBack = { leavePlayer() },
                        onCopyInviteLink = { copyToClipboard(it) },
                        onTogglePause = {
                            val paused = engine.togglePause()
                            if (isWatchPartyMode.value) {
                                partyClient.sendControl(
                                    if (paused) "pause" else "play",
                                    engine.state.value.positionSec,
                                    paused
                                )
                            }
                        },
                        onSeekTo = { target ->
                            engine.seekAbsolute(target)
                            if (isWatchPartyMode.value) {
                                partyClient.sendControl("seek", target, engine.state.value.isPaused)
                            }
                        },
                        onSeekRelative = { delta ->
                            val target = (engine.state.value.positionSec + delta).coerceAtLeast(0.0)
                            engine.seekAbsolute(target)
                            if (isWatchPartyMode.value) {
                                partyClient.sendControl("seek", target, engine.state.value.isPaused)
                            }
                        },
                        onSendChat = { partyClient.sendChat(it) },
                        onToggleSmoothMotion = { enabled ->
                            engine.setSmoothMotion(enabled)
                            scope.launch {
                                prefs.updateVideoSettings(enabled, engine.state.value.upscalerMode, engine.state.value.autoHdrEnabled)
                            }
                        },
                        onSelectUpscaler = { mode ->
                            engine.setUpscaler(mode)
                            scope.launch {
                                prefs.updateVideoSettings(engine.state.value.smoothMotion60fps, mode, engine.state.value.autoHdrEnabled)
                            }
                        },
                        onToggleAutoHdr = { enabled ->
                            engine.setAutoHdr(enabled)
                            scope.launch {
                                prefs.updateVideoSettings(engine.state.value.smoothMotion60fps, engine.state.value.upscalerMode, enabled)
                            }
                        },
                        onSelectAudioTrack = { engine.selectAudioTrack(it) },
                        onSelectSubtitleTrack = { engine.selectSubtitleTrack(it) }
                    )
                } else {
                    HomeScreen(
                        settings = settings,
                        partyState = partyState,
                        jellyfinClient = jellyfinClient,
                        updateStatusMessage = updateStatusMsg,
                        isCheckingUpdate = isCheckingUpdate,
                        isStartingHost = isStartingHost,
                        onJoinWatchParty = { link, nick, password ->
                            val parsed = WatchPartyClient.parseInviteLink(link)
                            if (parsed == null) {
                                Toast.makeText(
                                    this@MainActivity,
                                    "Could not parse Watch Party link. Use the https://.../join/CODE link.",
                                    Toast.LENGTH_LONG
                                ).show()
                            } else {
                                WatchPartyHostService.stop(this@MainActivity)
                                scope.launch { prefs.recordPartyLink(link) }
                                lastLoadedPartyMediaKey = null
                                isWatchPartyMode.value = true
                                inPlayerScreen.value = true
                                partyClient.connect(parsed, nick, password)
                            }
                        },
                        onStartHostWatchParty = { nick, password, allowAnyone, allowGuestStream ->
                            scope.launch {
                                val relay = settings.effectiveRelayUrl
                                if (relay.isBlank()) {
                                    Toast.makeText(this@MainActivity, "Set a Relay URL in the Enhance tab first.", Toast.LENGTH_LONG).show()
                                    return@launch
                                }
                                isStartingHost = true
                                prefs.updateHostOptions(password, allowAnyone, allowGuestStream)
                                val res = partyClient.createAndHostRoom(relay, nick, password, allowAnyone)
                                isStartingHost = false
                                res.onSuccess { inviteUrl ->
                                    val roomCode = partyClient.roomState.value.roomCode
                                    WatchPartyHostService.start(this@MainActivity, roomCode)
                                    isWatchPartyMode.value = true
                                    val pwInfo = if (password.isNotBlank()) " (PW: $password)" else ""
                                    copyToClipboard(inviteUrl, "Hosting $roomCode$pwInfo — Discord link copied! Now pick a Jellyfin video or Stream.")
                                }.onFailure { err ->
                                    Toast.makeText(this@MainActivity, "Could not start hosting: ${err.message}", Toast.LENGTH_LONG).show()
                                }
                            }
                        },
                        onOpenHostedPlayer = {
                            isWatchPartyMode.value = true
                            inPlayerScreen.value = true
                        },
                        onEndHostedParty = { endHostedParty() },
                        onCopyInviteLink = { copyToClipboard(it) },
                        onPlayDirectStream = { url, title ->
                            val hosting = partyClient.roomState.value.isHost
                            isWatchPartyMode.value = hosting
                            inPlayerScreen.value = true
                            engine.loadMedia(url = url, title = title)
                            if (hosting) {
                                val mediaKey = UUID.randomUUID().toString().replace("-", "").take(12)
                                lastLoadedPartyMediaKey = mediaKey
                                partyClient.publishHostMedia(
                                    WatchPartyMedia(
                                        kind = "url",
                                        title = title,
                                        url = url,
                                        webHlsPath = if (url.contains(".m3u8", true) || url.contains(".mp4", true)) url else null,
                                        mediaKey = mediaKey
                                    ),
                                    positionSec = 0.0,
                                    isPaused = false
                                )
                            }
                        },
                        onPlayJellyfinItem = { info ->
                            val hosting = partyClient.roomState.value.isHost
                            isWatchPartyMode.value = hosting
                            inPlayerScreen.value = true
                            engine.loadMedia(
                                url = info.directPlayUrl,
                                title = info.title,
                                subtitleUrls = info.subtitleUrls,
                                startSeconds = info.resumeSeconds
                            )
                            if (hosting) {
                                val mediaKey = UUID.randomUUID().toString().replace("-", "").take(12)
                                lastLoadedPartyMediaKey = mediaKey
                                val allowGuest = settings.hostAllowGuestStream
                                partyClient.publishHostMedia(
                                    WatchPartyMedia(
                                        kind = "jellyfin",
                                        title = info.title,
                                        url = if (allowGuest) info.directPlayUrl else "",
                                        fallbackProxyPath = if (allowGuest) info.directPlayUrl else null,
                                        webHlsPath = if (allowGuest) info.safariHlsUrl else null,
                                        jellyfinServerUrl = info.serverUrl,
                                        jellyfinItemId = info.itemId,
                                        subtitlePaths = if (allowGuest) info.subtitleUrls else emptyList(),
                                        mediaKey = mediaKey
                                    ),
                                    positionSec = info.resumeSeconds,
                                    isPaused = false
                                )
                            }
                        },
                        onSaveNickname = { scope.launch { prefs.updateNickname(it) } },
                        onUpdateVideoSettings = { s60, up, hdr ->
                            engine.setSmoothMotion(s60)
                            engine.setUpscaler(up)
                            engine.setAutoHdr(hdr)
                            scope.launch { prefs.updateVideoSettings(s60, up, hdr) }
                        },
                        onUpdateFullscreenToasts = { scope.launch { prefs.updateFullscreenToasts(it) } },
                        onSaveJellyfinSession = { url, name, uid, uname, tok, devId ->
                            scope.launch { prefs.saveJellyfinSession(url, name, uid, uname, tok, devId) }
                        },
                        onSignOutJellyfin = { scope.launch { prefs.clearJellyfinSession() } },
                        onEnsureDeviceId = { prefs.ensureDeviceId() },
                        onSaveM3uUrl = { scope.launch { prefs.saveM3uUrl(it) } },
                        onUpdateGitHubRepo = { scope.launch { prefs.updateGitHubRepo(it) } },
                        onUpdateRelayUrl = {
                            scope.launch {
                                prefs.updateRelayUrl(it)
                                Toast.makeText(this@MainActivity, "Relay URL saved", Toast.LENGTH_SHORT).show()
                            }
                        },
                        onCheckUpdatesNow = {
                            scope.launch {
                                val repo = prefs.settingsFlow.first().effectiveUpdateRepo
                                if (repo.isBlank()) {
                                    updateStatusMsg = "Enter a GitHub repository first (e.g. yourname/rtx-iptv-player)."
                                    return@launch
                                }
                                isCheckingUpdate = true
                                updateStatusMsg = "Checking github.com/$repo..."
                                runCatching { AppUpdater.checkForUpdate(repo) }
                                    .onSuccess { info ->
                                        if (info.isUpdateAvailable) {
                                            pendingUpdate = info
                                            updateStatusMsg = "Update available: v${info.latestVersion}"
                                        } else {
                                            updateStatusMsg = "You're up to date (v${info.currentVersion})."
                                        }
                                    }
                                    .onFailure { updateStatusMsg = "Update check failed: ${it.message}" }
                                isCheckingUpdate = false
                            }
                        }
                    )
                }

                // Room Password Prompt if Host requires a password (e.g. opened via deep link or wrong password)
                if (isWatchPartyMode.value && partyState.requiresPasswordAuth) {
                    var promptPw by remember { mutableStateOf("") }
                    AlertDialog(
                        onDismissRequest = { leavePlayer() },
                        title = { Text("Room Password Required") },
                        text = {
                            Column {
                                Text("Enter the Watch Party password provided by the Host:")
                                Spacer(Modifier.height(10.dp))
                                OutlinedTextField(
                                    value = promptPw,
                                    onValueChange = { promptPw = it },
                                    label = { Text("Room Password") },
                                    singleLine = true,
                                    visualTransformation = PasswordVisualTransformation(),
                                    modifier = Modifier.fillMaxWidth()
                                )
                            }
                        },
                        confirmButton = {
                            TextButton(
                                enabled = promptPw.isNotBlank(),
                                onClick = { partyClient.retryWithPassword(promptPw.trim()) }
                            ) {
                                Text("Join")
                            }
                        },
                        dismissButton = {
                            TextButton(onClick = { leavePlayer() }) {
                                Text("Cancel")
                            }
                        }
                    )
                }

                // OTA Update Confirmation & Live Download Dialog
                val update = pendingUpdate
                if (update != null) {
                    AlertDialog(
                        onDismissRequest = { if (!isDownloadingUpdate) pendingUpdate = null },
                        title = { Text("Update Available — v${update.latestVersion}") },
                        text = {
                            Column {
                                Text("Current: v${update.currentVersion}  →  Latest: v${update.latestVersion}")
                                if (update.releaseNotes.isNotBlank()) {
                                    Spacer(Modifier.height(8.dp))
                                    Text(update.releaseNotes.take(400))
                                }
                                if (isDownloadingUpdate) {
                                    Spacer(Modifier.height(12.dp))
                                    LinearProgressIndicator(
                                        progress = { downloadProgress },
                                        color = NvidiaGreen,
                                        modifier = Modifier.fillMaxWidth()
                                    )
                                    Text("Downloading APK... ${(downloadProgress * 100).toInt()}%")
                                }
                            }
                        },
                        confirmButton = {
                            TextButton(
                                enabled = !isDownloadingUpdate,
                                onClick = {
                                    if (update.apkDownloadUrl.isNullOrBlank()) {
                                        startActivity(Intent(Intent.ACTION_VIEW, Uri.parse(update.releasePageUrl)))
                                        pendingUpdate = null
                                    } else {
                                        scope.launch {
                                            isDownloadingUpdate = true
                                            downloadProgress = 0f
                                            runCatching {
                                                val apk = AppUpdater.downloadApk(this@MainActivity, update) { p ->
                                                    downloadProgress = p
                                                }
                                                AppUpdater.launchApkInstaller(this@MainActivity, apk)
                                                pendingUpdate = null
                                            }.onFailure { err ->
                                                Toast.makeText(this@MainActivity, "Download failed: ${err.message}", Toast.LENGTH_LONG).show()
                                            }
                                            isDownloadingUpdate = false
                                        }
                                    }
                                }
                            ) {
                                Text(if (update.apkDownloadUrl.isNullOrBlank()) "Open Release" else "Download & Install")
                            }
                        },
                        dismissButton = {
                            if (!isDownloadingUpdate) {
                                TextButton(onClick = { pendingUpdate = null }) {
                                    Text("Later")
                                }
                            }
                        }
                    )
                }
            }
        }
    }

    private suspend fun handlePartySync(msg: PartyWireMessage, settings: UserSettings) {
        val roomState = partyClient.roomState.value
        // If we are the Host, ignore our own periodic sync echo (only apply remote guest controls when allowAnyoneControl == true)
        if (roomState.isHost) {
            if (msg.sender != null && msg.sender != settings.nickname && roomState.allowAnyoneControl) {
                if (engine.state.value.isPaused != msg.isPaused) engine.setPaused(msg.isPaused)
                val drift = kotlin.math.abs(engine.state.value.positionSec - msg.positionSec)
                if (drift > 2.5) engine.seekAbsolute(msg.positionSec)
            }
            return
        }

        val media = msg.media
        val estimatedServerNow = System.currentTimeMillis() + roomState.clockOffsetMs
        val elapsed = if (msg.isPaused || msg.serverTimeMs <= 0L) 0.0
        else ((estimatedServerNow - msg.serverTimeMs) / 1000.0).coerceIn(0.0, 15.0)
        val targetStart = (msg.positionSec + elapsed).coerceAtLeast(0.0)

        if (media != null && media.mediaKey.isNotBlank() && media.mediaKey != lastLoadedPartyMediaKey) {
            lastLoadedPartyMediaKey = media.mediaKey

            when (media.kind.lowercase()) {
                "local" -> {
                    val streamUrl = partyClient.resolveRelativeHostUrl(media.url)
                    engine.loadMedia(url = streamUrl, title = media.title, startSeconds = targetStart)
                }
                "jellyfin" -> {
                    val sameServer = settings.isJellyfinSignedIn &&
                        !media.jellyfinServerUrl.isNullOrBlank() &&
                        JellyfinApiClient.normalizeServerUrl(settings.jellyfinServerUrl)
                            .equals(JellyfinApiClient.normalizeServerUrl(media.jellyfinServerUrl), ignoreCase = true)

                    if (sameServer && !media.jellyfinItemId.isNullOrBlank()) {
                        val direct = runCatching {
                            jellyfinClient.resolveDirectPlay(
                                settings.jellyfinServerUrl,
                                settings.jellyfinUserId,
                                settings.jellyfinAccessToken,
                                settings.jellyfinDeviceId,
                                media.jellyfinItemId,
                                media.title
                            )
                        }.getOrNull()

                        if (direct != null) {
                            engine.loadMedia(
                                url = direct.directPlayUrl,
                                title = media.title,
                                subtitleUrls = direct.subtitleUrls,
                                startSeconds = targetStart
                            )
                        } else if (!media.fallbackProxyPath.isNullOrBlank()) {
                            val proxyUrl = partyClient.resolveRelativeHostUrl(media.fallbackProxyPath)
                            val subUrls = media.subtitlePaths.map { partyClient.resolveRelativeHostUrl(it) }
                            engine.loadMedia(url = proxyUrl, title = media.title, subtitleUrls = subUrls, startSeconds = targetStart)
                        }
                    } else if (!media.fallbackProxyPath.isNullOrBlank()) {
                        val proxyUrl = partyClient.resolveRelativeHostUrl(media.fallbackProxyPath)
                        val subUrls = media.subtitlePaths.map { partyClient.resolveRelativeHostUrl(it) }
                        engine.loadMedia(url = proxyUrl, title = media.title, subtitleUrls = subUrls, startSeconds = targetStart)
                    } else {
                        engine.showOsdMessage("Sign into Jellyfin to play this item", 5000)
                    }
                }
                "youtube" -> {
                    if (!media.fallbackProxyPath.isNullOrBlank()) {
                        val videoUrl = partyClient.resolveRelativeHostUrl(media.fallbackProxyPath)
                        val audioUrl = media.fallbackAudioProxyPath?.let { partyClient.resolveRelativeHostUrl(it) }
                        engine.loadMedia(
                            url = videoUrl,
                            title = media.title,
                            audioUrl = audioUrl,
                            startSeconds = targetStart
                        )
                    } else {
                        engine.loadMedia(url = media.url, title = media.title, startSeconds = targetStart)
                    }
                }
                else -> {
                    val resolved = partyClient.resolveRelativeHostUrl(media.url)
                    engine.loadMedia(url = resolved, title = media.title, startSeconds = targetStart)
                }
            }

            if (msg.isPaused) {
                delay(400)
                engine.setPaused(true)
            }
            return
        }

        // Apply play/pause & 3-tier smooth drift correction
        val localState = engine.state.value
        if (localState.isPaused != msg.isPaused) {
            engine.setPaused(msg.isPaused)
        }

        val (drift, correction) = WatchPartyClient.computeDriftCorrection(
            serverPositionSec = msg.positionSec,
            serverTimeMs = msg.serverTimeMs,
            serverPaused = msg.isPaused,
            localPositionSec = localState.positionSec,
            clockOffsetMs = roomState.clockOffsetMs
        )
        lastReportedDrift = drift

        when (correction) {
            is SyncCorrection.None -> Unit
            is SyncCorrection.AdjustSpeed -> engine.setSpeed(correction.speed)
            is SyncCorrection.HardSeek -> {
                engine.setSpeed(1.0)
                engine.seekAbsolute(correction.targetSec)
            }
        }
    }

    override fun onNewIntent(intent: Intent) {
        super.onNewIntent(intent)
        setIntent(intent)
        extractDeepLink(intent)
    }

    private fun extractDeepLink(intent: Intent?) {
        val data = intent?.dataString ?: return
        if (data.startsWith("rtxiptv://", ignoreCase = true) ||
            data.contains("/join/", ignoreCase = true)
        ) {
            pendingDeepLink.value = data
        }
    }

    private fun applyWindowColorMode(hdr: Boolean) {
        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.O) {
            window.colorMode = if (hdr) {
                ActivityInfo.COLOR_MODE_HDR
            } else {
                ActivityInfo.COLOR_MODE_DEFAULT
            }
        }
    }

    private fun applyImmersiveSystemBars(immersive: Boolean) {
        val controller = WindowCompat.getInsetsController(window, window.decorView)
        if (immersive) {
            controller.systemBarsBehavior =
                WindowInsetsControllerCompat.BEHAVIOR_SHOW_TRANSIENT_BARS_BY_SWIPE
            controller.hide(WindowInsetsCompat.Type.systemBars())
        } else {
            controller.show(WindowInsetsCompat.Type.systemBars())
        }
    }

    override fun onDestroy() {
        WatchPartyHostService.stop(this)
        partyClient.disconnect()
        engine.destroy()
        super.onDestroy()
    }
}
