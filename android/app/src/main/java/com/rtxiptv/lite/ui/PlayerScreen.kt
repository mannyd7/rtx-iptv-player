package com.rtxiptv.lite.ui

import android.content.res.Configuration
import android.view.SurfaceHolder
import android.view.SurfaceView
import androidx.compose.animation.AnimatedVisibility
import androidx.compose.animation.fadeIn
import androidx.compose.animation.fadeOut
import androidx.compose.foundation.BorderStroke
import androidx.compose.foundation.background
import androidx.compose.foundation.clickable
import androidx.compose.foundation.interaction.MutableInteractionSource
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.ExperimentalLayoutApi
import androidx.compose.foundation.layout.FlowRow
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.Spacer
import androidx.compose.foundation.layout.aspectRatio
import androidx.compose.foundation.layout.fillMaxHeight
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.height
import androidx.compose.foundation.layout.imePadding
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.size
import androidx.compose.foundation.layout.width
import androidx.compose.foundation.lazy.LazyColumn
import androidx.compose.foundation.lazy.LazyRow
import androidx.compose.foundation.lazy.items
import androidx.compose.foundation.lazy.rememberLazyListState
import androidx.compose.foundation.rememberScrollState
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.foundation.verticalScroll
import androidx.compose.material.icons.Icons
import androidx.compose.material.icons.automirrored.filled.ArrowBack
import androidx.compose.material.icons.automirrored.filled.Send
import androidx.compose.material.icons.filled.ChatBubble
import androidx.compose.material.icons.filled.Close
import androidx.compose.material.icons.filled.ContentCopy
import androidx.compose.material.icons.filled.Forward10
import androidx.compose.material.icons.filled.Lock
import androidx.compose.material.icons.filled.Pause
import androidx.compose.material.icons.filled.PlayArrow
import androidx.compose.material.icons.filled.Replay10
import androidx.compose.material.icons.filled.Tune
import androidx.compose.material3.CircularProgressIndicator
import androidx.compose.material3.ExperimentalMaterial3Api
import androidx.compose.material3.FilterChip
import androidx.compose.material3.FilterChipDefaults
import androidx.compose.material3.HorizontalDivider
import androidx.compose.material3.Icon
import androidx.compose.material3.IconButton
import androidx.compose.material3.ModalBottomSheet
import androidx.compose.material3.OutlinedTextField
import androidx.compose.material3.Slider
import androidx.compose.material3.SliderDefaults
import androidx.compose.material3.Surface
import androidx.compose.material3.Switch
import androidx.compose.material3.SwitchDefaults
import androidx.compose.material3.Text
import androidx.compose.material3.rememberModalBottomSheetState
import androidx.compose.runtime.Composable
import androidx.compose.runtime.LaunchedEffect
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableFloatStateOf
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.setValue
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.draw.clip
import androidx.compose.ui.graphics.Brush
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.platform.LocalConfiguration
import androidx.compose.ui.text.font.FontStyle
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.text.style.TextOverflow
import androidx.compose.ui.unit.dp
import androidx.compose.ui.unit.sp
import androidx.compose.ui.viewinterop.AndroidView
import com.rtxiptv.lite.data.UpscalerMode
import com.rtxiptv.lite.engine.MpvPlayerEngine
import com.rtxiptv.lite.engine.PlayerUiState
import com.rtxiptv.lite.party.ChatMessageItem
import com.rtxiptv.lite.party.PartyConnectionState
import com.rtxiptv.lite.party.PartyRoomState
import com.rtxiptv.lite.ui.theme.BgBase
import com.rtxiptv.lite.ui.theme.BgCard
import com.rtxiptv.lite.ui.theme.BgPanel
import com.rtxiptv.lite.ui.theme.BorderSubtle
import com.rtxiptv.lite.ui.theme.NvidiaGreen
import com.rtxiptv.lite.ui.theme.NvidiaGreenBright
import com.rtxiptv.lite.ui.theme.TextPrimary
import com.rtxiptv.lite.ui.theme.TextSecondary
import kotlinx.coroutines.delay

@OptIn(ExperimentalMaterial3Api::class, ExperimentalLayoutApi::class)
@Composable
fun PlayerScreen(
    engine: MpvPlayerEngine,
    playerState: PlayerUiState,
    partyState: PartyRoomState,
    isWatchPartyMode: Boolean,
    latestToast: ChatMessageItem?,
    onBack: () -> Unit,
    onCopyInviteLink: (String) -> Unit,
    onTogglePause: () -> Unit,
    onSeekTo: (Double) -> Unit,
    onSeekRelative: (Double) -> Unit,
    onSendChat: (String) -> Unit,
    onToggleSmoothMotion: (Boolean) -> Unit,
    onSelectUpscaler: (UpscalerMode) -> Unit,
    onToggleAutoHdr: (Boolean) -> Unit,
    onSelectAudioTrack: (Int) -> Unit,
    onSelectSubtitleTrack: (Int) -> Unit
) {
    val config = LocalConfiguration.current
    val isLandscape = config.orientation == Configuration.ORIENTATION_LANDSCAPE

    var hudVisible by remember { mutableStateOf(true) }
    var landscapeChatOpen by remember { mutableStateOf(false) }
    var showEnhanceSheet by remember { mutableStateOf(false) }
    var isDraggingSeek by remember { mutableStateOf(false) }
    var dragSeekSec by remember { mutableFloatStateOf(0f) }

    val canControlPlayback = !isWatchPartyMode || partyState.isHost || partyState.allowAnyoneControl

    // Auto-hide HUD after 3.5s when playing
    LaunchedEffect(hudVisible, playerState.isPaused, isDraggingSeek) {
        if (hudVisible && !playerState.isPaused && !isDraggingSeek) {
            delay(3500)
            hudVisible = false
        }
    }

    val videoSurface: @Composable (Modifier) -> Unit = { mod ->
        Box(
            modifier = mod
                .background(Color.Black)
                .clickable(
                    interactionSource = remember { MutableInteractionSource() },
                    indication = null
                ) { hudVisible = !hudVisible }
        ) {
            AndroidView(
                modifier = Modifier.fillMaxSize(),
                factory = { ctx ->
                    SurfaceView(ctx).apply {
                        keepScreenOn = true
                        holder.addCallback(object : SurfaceHolder.Callback {
                            override fun surfaceCreated(holder: SurfaceHolder) {
                                engine.attachSurface(holder.surface)
                            }
                            override fun surfaceChanged(holder: SurfaceHolder, format: Int, width: Int, height: Int) {
                                engine.setSurfaceSize(width, height)
                            }
                            override fun surfaceDestroyed(holder: SurfaceHolder) {
                                engine.detachSurface()
                            }
                        })
                    }
                }
            )

            if (playerState.isBuffering) {
                CircularProgressIndicator(
                    color = NvidiaGreen,
                    modifier = Modifier.align(Alignment.Center)
                )
            }

            // Floating Fullscreen Chat Toast when landscape drawer is collapsed
            if (isWatchPartyMode && isLandscape && !landscapeChatOpen && latestToast != null && !latestToast.isSystem) {
                Surface(
                    color = Color(0xCC0B0F14),
                    border = BorderStroke(1.dp, NvidiaGreen),
                    shape = RoundedCornerShape(10.dp),
                    modifier = Modifier
                        .align(Alignment.TopEnd)
                        .padding(top = 56.dp, end = 16.dp)
                ) {
                    Row(
                        modifier = Modifier.padding(horizontal = 12.dp, vertical = 7.dp),
                        verticalAlignment = Alignment.CenterVertically
                    ) {
                        Text(
                            text = "${latestToast.sender}: ",
                            color = NvidiaGreenBright,
                            fontWeight = FontWeight.Bold,
                            fontSize = 13.sp
                        )
                        Text(
                            text = latestToast.text,
                            color = TextPrimary,
                            fontSize = 13.sp,
                            maxLines = 2,
                            overflow = TextOverflow.Ellipsis
                        )
                    }
                }
            }

            // Auto-hiding Player Overlay HUD
            AnimatedVisibility(
                visible = hudVisible,
                enter = fadeIn(),
                exit = fadeOut(),
                modifier = Modifier.fillMaxSize()
            ) {
                Box(modifier = Modifier.fillMaxSize()) {
                    // Top Gradient Bar
                    Row(
                        modifier = Modifier
                            .fillMaxWidth()
                            .align(Alignment.TopCenter)
                            .background(
                                Brush.verticalGradient(listOf(Color(0xCC000000), Color.Transparent))
                            )
                            .padding(horizontal = 10.dp, vertical = 8.dp),
                        verticalAlignment = Alignment.CenterVertically
                    ) {
                        IconButton(onClick = onBack) {
                            Icon(Icons.AutoMirrored.Filled.ArrowBack, contentDescription = "Back", tint = TextPrimary)
                        }
                        Column(modifier = Modifier.weight(1f)) {
                            Text(
                                text = playerState.title.ifBlank {
                                    if (isWatchPartyMode) "Room ${partyState.roomCode}" else "Playing"
                                },
                                color = TextPrimary,
                                fontWeight = FontWeight.Bold,
                                fontSize = 14.sp,
                                maxLines = 1,
                                overflow = TextOverflow.Ellipsis
                            )
                            Text(
                                text = buildList {
                                    add(playerState.telemetryBadge)
                                    if (isWatchPartyMode) {
                                        val conn = when (partyState.connectionState) {
                                            PartyConnectionState.CONNECTED -> "Room ${partyState.roomCode} (${partyState.rttMs}ms)"
                                            PartyConnectionState.CONNECTING -> "Connecting..."
                                            PartyConnectionState.DISCONNECTED -> "Reconnecting..."
                                        }
                                        add(conn)
                                    }
                                }.joinToString("  •  "),
                                color = NvidiaGreenBright,
                                fontSize = 11.sp,
                                maxLines = 1,
                                overflow = TextOverflow.Ellipsis
                            )
                        }

                        // Copy Discord Invite Link when Hosting
                        if (isWatchPartyMode && partyState.isHost && partyState.inviteUrl.isNotBlank()) {
                            IconButton(onClick = { onCopyInviteLink(partyState.inviteUrl) }) {
                                Icon(Icons.Default.ContentCopy, contentDescription = "Copy Invite Link", tint = NvidiaGreenBright)
                            }
                        }

                        // Enhancements & Tracks Sheet Trigger
                        IconButton(onClick = { showEnhanceSheet = true }) {
                            Icon(Icons.Default.Tune, contentDescription = "Enhance & Tracks", tint = NvidiaGreenBright)
                        }

                        if (isWatchPartyMode && isLandscape) {
                            IconButton(onClick = { landscapeChatOpen = !landscapeChatOpen }) {
                                Icon(
                                    Icons.Default.ChatBubble,
                                    contentDescription = "Toggle Chat",
                                    tint = if (landscapeChatOpen) NvidiaGreenBright else TextPrimary
                                )
                            }
                        }
                    }

                    // Center Transport Controls
                    Row(
                        modifier = Modifier.align(Alignment.Center),
                        horizontalArrangement = Arrangement.spacedBy(22.dp),
                        verticalAlignment = Alignment.CenterVertically
                    ) {
                        if (canControlPlayback) {
                            IconButton(
                                onClick = { onSeekRelative(-10.0) },
                                modifier = Modifier
                                    .size(46.dp)
                                    .clip(RoundedCornerShape(23.dp))
                                    .background(Color(0x88000000))
                            ) {
                                Icon(Icons.Default.Replay10, contentDescription = "-10s", tint = TextPrimary)
                            }
                            IconButton(
                                onClick = onTogglePause,
                                modifier = Modifier
                                    .size(60.dp)
                                    .clip(RoundedCornerShape(30.dp))
                                    .background(Color(0xCC76B900))
                            ) {
                                Icon(
                                    if (playerState.isPaused) Icons.Default.PlayArrow else Icons.Default.Pause,
                                    contentDescription = "Play/Pause",
                                    tint = Color(0xFF0A0D06),
                                    modifier = Modifier.size(34.dp)
                                )
                            }
                            IconButton(
                                onClick = { onSeekRelative(10.0) },
                                modifier = Modifier
                                    .size(46.dp)
                                    .clip(RoundedCornerShape(23.dp))
                                    .background(Color(0x88000000))
                            ) {
                                Icon(Icons.Default.Forward10, contentDescription = "+10s", tint = TextPrimary)
                            }
                        } else {
                            Surface(
                                color = Color(0x99000000),
                                shape = RoundedCornerShape(20.dp)
                            ) {
                                Row(
                                    modifier = Modifier.padding(horizontal = 14.dp, vertical = 7.dp),
                                    verticalAlignment = Alignment.CenterVertically
                                ) {
                                    Icon(Icons.Default.Lock, contentDescription = null, tint = NvidiaGreenBright, modifier = Modifier.size(16.dp))
                                    Spacer(Modifier.width(6.dp))
                                    Text("Synced to PC Host", color = TextPrimary, fontSize = 12.sp)
                                }
                            }
                        }
                    }

                    // Bottom Seek Bar
                    if (playerState.durationSec > 1.0) {
                        val displayPos = if (isDraggingSeek) dragSeekSec.toDouble() else playerState.positionSec
                        Column(
                            modifier = Modifier
                                .fillMaxWidth()
                                .align(Alignment.BottomCenter)
                                .background(
                                    Brush.verticalGradient(listOf(Color.Transparent, Color(0xCC000000)))
                                )
                                .padding(horizontal = 14.dp, vertical = 6.dp)
                        ) {
                            Slider(
                                value = displayPos.toFloat().coerceIn(0f, playerState.durationSec.toFloat().coerceAtLeast(1f)),
                                valueRange = 0f..playerState.durationSec.toFloat().coerceAtLeast(1f),
                                enabled = canControlPlayback,
                                onValueChange = {
                                    isDraggingSeek = true
                                    dragSeekSec = it
                                },
                                onValueChangeFinished = {
                                    isDraggingSeek = false
                                    onSeekTo(dragSeekSec.toDouble())
                                },
                                colors = SliderDefaults.colors(
                                    thumbColor = NvidiaGreenBright,
                                    activeTrackColor = NvidiaGreen,
                                    inactiveTrackColor = Color(0x55FFFFFF)
                                )
                            )
                            Row(
                                modifier = Modifier.fillMaxWidth(),
                                horizontalArrangement = Arrangement.SpaceBetween
                            ) {
                                Text(formatTime(displayPos), color = TextPrimary, fontSize = 11.sp)
                                Text(formatTime(playerState.durationSec), color = TextSecondary, fontSize = 11.sp)
                            }
                        }
                    }
                }
            }
        }
    }

    // Adaptive Layout: Portrait Watch Party Split vs Landscape Fullscreen + Drawer
    if (isWatchPartyMode && !isLandscape) {
        Column(
            modifier = Modifier
                .fillMaxSize()
                .background(BgBase)
                .imePadding()
        ) {
            videoSurface(Modifier.fillMaxWidth().aspectRatio(16f / 9f))
            WatchPartyChatPanel(
                partyState = partyState,
                onSendChat = onSendChat,
                onCloseDrawer = null,
                modifier = Modifier.fillMaxWidth().weight(1f)
            )
        }
    } else {
        Row(
            modifier = Modifier
                .fillMaxSize()
                .background(Color.Black)
                .imePadding()
        ) {
            videoSurface(Modifier.weight(1f).fillMaxHeight())
            if (isWatchPartyMode && landscapeChatOpen) {
                WatchPartyChatPanel(
                    partyState = partyState,
                    onSendChat = onSendChat,
                    onCloseDrawer = { landscapeChatOpen = false },
                    modifier = Modifier.width(310.dp).fillMaxHeight()
                )
            }
        }
    }

    // Video Enhancements + Audio/Subtitle Bottom Sheet
    if (showEnhanceSheet) {
        val sheetState = rememberModalBottomSheetState(skipPartiallyExpanded = true)
        ModalBottomSheet(
            onDismissRequest = { showEnhanceSheet = false },
            sheetState = sheetState,
            containerColor = BgPanel
        ) {
            Column(
                modifier = Modifier
                    .fillMaxWidth()
                    .verticalScroll(rememberScrollState())
                    .padding(horizontal = 18.dp, vertical = 8.dp),
                verticalArrangement = Arrangement.spacedBy(12.dp)
            ) {
                Text("Video Enhancements & Tracks", color = TextPrimary, fontWeight = FontWeight.Bold, fontSize = 17.sp)

                Row(verticalAlignment = Alignment.CenterVertically) {
                    Column(modifier = Modifier.weight(1f)) {
                        Text("60FPS Smooth Motion", color = TextPrimary, fontWeight = FontWeight.SemiBold)
                        Text("Smooth frame pacing for 60/90/120Hz screens", color = TextSecondary, fontSize = 12.sp)
                    }
                    Switch(
                        checked = playerState.smoothMotion60fps,
                        onCheckedChange = onToggleSmoothMotion,
                        colors = SwitchDefaults.colors(checkedThumbColor = Color(0xFF0A0D06), checkedTrackColor = NvidiaGreen)
                    )
                }

                Text("GPU Upscaler", color = TextPrimary, fontWeight = FontWeight.SemiBold)
                FlowRow(horizontalArrangement = Arrangement.spacedBy(8.dp), verticalArrangement = Arrangement.spacedBy(6.dp)) {
                    UpscalerMode.entries.forEach { mode ->
                        FilterChip(
                            selected = playerState.upscalerMode == mode,
                            onClick = { onSelectUpscaler(mode) },
                            label = { Text(mode.label) },
                            colors = FilterChipDefaults.filterChipColors(
                                selectedContainerColor = Color(0xFF203308),
                                selectedLabelColor = NvidiaGreenBright
                            )
                        )
                    }
                }

                Row(verticalAlignment = Alignment.CenterVertically) {
                    Column(modifier = Modifier.weight(1f)) {
                        Text("Auto HDR (SDR → HDR)", color = TextPrimary, fontWeight = FontWeight.SemiBold)
                        Text(
                            if (playerState.isSourceHdr) "Native HDR stream detected (pass-through active)"
                            else "Inverse tone mapping on HDR OLED screens",
                            color = TextSecondary,
                            fontSize = 12.sp
                        )
                    }
                    Switch(
                        checked = playerState.autoHdrEnabled,
                        onCheckedChange = onToggleAutoHdr,
                        colors = SwitchDefaults.colors(checkedThumbColor = Color(0xFF0A0D06), checkedTrackColor = NvidiaGreen)
                    )
                }

                if (playerState.audioTracks.isNotEmpty()) {
                    HorizontalDivider(color = BorderSubtle)
                    Text("Audio Track", color = TextPrimary, fontWeight = FontWeight.SemiBold)
                    FlowRow(horizontalArrangement = Arrangement.spacedBy(8.dp), verticalArrangement = Arrangement.spacedBy(6.dp)) {
                        playerState.audioTracks.forEach { tr ->
                            FilterChip(
                                selected = tr.selected,
                                onClick = { onSelectAudioTrack(tr.id) },
                                label = { Text(tr.label) },
                                colors = FilterChipDefaults.filterChipColors(
                                    selectedContainerColor = Color(0xFF203308),
                                    selectedLabelColor = NvidiaGreenBright
                                )
                            )
                        }
                    }
                }

                if (playerState.subtitleTracks.isNotEmpty()) {
                    HorizontalDivider(color = BorderSubtle)
                    Text("Subtitles", color = TextPrimary, fontWeight = FontWeight.SemiBold)
                    FlowRow(horizontalArrangement = Arrangement.spacedBy(8.dp), verticalArrangement = Arrangement.spacedBy(6.dp)) {
                        val anySelected = playerState.subtitleTracks.any { it.selected }
                        FilterChip(
                            selected = !anySelected,
                            onClick = { onSelectSubtitleTrack(0) },
                            label = { Text("Off") },
                            colors = FilterChipDefaults.filterChipColors(
                                selectedContainerColor = Color(0xFF203308),
                                selectedLabelColor = NvidiaGreenBright
                            )
                        )
                        playerState.subtitleTracks.forEach { tr ->
                            FilterChip(
                                selected = tr.selected,
                                onClick = { onSelectSubtitleTrack(tr.id) },
                                label = { Text(tr.label) },
                                colors = FilterChipDefaults.filterChipColors(
                                    selectedContainerColor = Color(0xFF203308),
                                    selectedLabelColor = NvidiaGreenBright
                                )
                            )
                        }
                    }
                }

                Spacer(Modifier.height(16.dp))
            }
        }
    }
}

@Composable
private fun WatchPartyChatPanel(
    partyState: PartyRoomState,
    onSendChat: (String) -> Unit,
    onCloseDrawer: (() -> Unit)?,
    modifier: Modifier = Modifier
) {
    var messageText by remember { mutableStateOf("") }
    val listState = rememberLazyListState()

    LaunchedEffect(partyState.chatMessages.size) {
        if (partyState.chatMessages.isNotEmpty()) {
            listState.animateScrollToItem(partyState.chatMessages.lastIndex)
        }
    }

    Column(
        modifier = modifier
            .background(BgPanel)
            .padding(10.dp)
    ) {
        // Room Header
        Row(verticalAlignment = Alignment.CenterVertically) {
            Text(
                text = if (partyState.isHost) "HOSTING • ${partyState.roomCode}" else "PARTY • ${partyState.roomCode}",
                color = NvidiaGreenBright,
                fontWeight = FontWeight.Bold,
                fontSize = 12.5.sp
            )
            Spacer(Modifier.width(8.dp))
            Text(
                text = "${partyState.members.size} watching",
                color = TextSecondary,
                fontSize = 11.5.sp
            )
            Spacer(Modifier.weight(1f))
            if (onCloseDrawer != null) {
                IconButton(onClick = onCloseDrawer, modifier = Modifier.size(28.dp)) {
                    Icon(Icons.Default.Close, contentDescription = "Close Chat", tint = TextSecondary, modifier = Modifier.size(18.dp))
                }
            }
        }

        // Participant Sync Pills
        if (partyState.members.isNotEmpty()) {
            LazyRow(
                horizontalArrangement = Arrangement.spacedBy(6.dp),
                modifier = Modifier.padding(vertical = 6.dp)
            ) {
                items(partyState.members, key = { it.id }) { m ->
                    Surface(
                        color = BgCard,
                        border = BorderStroke(1.dp, BorderSubtle),
                        shape = RoundedCornerShape(12.dp)
                    ) {
                        Row(modifier = Modifier.padding(horizontal = 9.dp, vertical = 4.dp)) {
                            Text(m.displayName, color = TextPrimary, fontSize = 11.5.sp, fontWeight = FontWeight.SemiBold)
                            Spacer(Modifier.width(5.dp))
                            Text(m.displayBadge, color = NvidiaGreenBright, fontSize = 11.sp)
                        }
                    }
                }
            }
        }

        HorizontalDivider(color = BorderSubtle)

        // Chat Message Feed
        LazyColumn(
            state = listState,
            modifier = Modifier
                .fillMaxWidth()
                .weight(1f)
                .padding(vertical = 6.dp),
            verticalArrangement = Arrangement.spacedBy(6.dp)
        ) {
            items(partyState.chatMessages) { msg ->
                if (msg.isSystem) {
                    Text(
                        text = "${msg.timestamp}  ${msg.text}",
                        color = TextSecondary,
                        fontSize = 11.sp,
                        fontStyle = FontStyle.Italic
                    )
                } else {
                    Column {
                        Row(verticalAlignment = Alignment.CenterVertically) {
                            Text(msg.timestamp, color = TextSecondary, fontSize = 10.sp)
                            Spacer(Modifier.width(5.dp))
                            Text(
                                msg.sender,
                                color = parseHexColor(msg.accentHex, NvidiaGreenBright),
                                fontWeight = FontWeight.Bold,
                                fontSize = 12.sp
                            )
                        }
                        Text(msg.text, color = TextPrimary, fontSize = 13.sp)
                    }
                }
            }
        }

        // Quick Emoji Reactions
        Row(
            horizontalArrangement = Arrangement.spacedBy(6.dp),
            modifier = Modifier.padding(bottom = 6.dp)
        ) {
            listOf("😂", "🔥", "😮", "👏", "💀").forEach { emoji ->
                Surface(
                    color = BgCard,
                    border = BorderStroke(1.dp, BorderSubtle),
                    shape = RoundedCornerShape(8.dp),
                    modifier = Modifier.clickable { onSendChat(emoji) }
                ) {
                    Text(emoji, fontSize = 14.sp, modifier = Modifier.padding(horizontal = 10.dp, vertical = 4.dp))
                }
            }
        }

        // Chat Input Row
        Row(verticalAlignment = Alignment.CenterVertically, horizontalArrangement = Arrangement.spacedBy(6.dp)) {
            OutlinedTextField(
                value = messageText,
                onValueChange = { messageText = it },
                placeholder = { Text("Say something...", fontSize = 13.sp) },
                singleLine = true,
                modifier = Modifier.weight(1f)
            )
            IconButton(
                onClick = {
                    val clean = messageText.trim()
                    if (clean.isNotEmpty()) {
                        messageText = ""
                        onSendChat(clean)
                    }
                },
                modifier = Modifier
                    .size(46.dp)
                    .clip(RoundedCornerShape(10.dp))
                    .background(NvidiaGreen)
            ) {
                Icon(Icons.AutoMirrored.Filled.Send, contentDescription = "Send", tint = Color(0xFF0A0D06))
            }
        }
    }
}

private fun parseHexColor(hex: String, fallback: Color): Color = runCatching {
    Color(android.graphics.Color.parseColor(hex))
}.getOrDefault(fallback)

private fun formatTime(seconds: Double): String {
    val total = seconds.toLong().coerceAtLeast(0L)
    val h = total / 3600
    val m = (total % 3600) / 60
    val s = total % 60
    return if (h > 0) "%d:%02d:%02d".format(h, m, s) else "%02d:%02d".format(m, s)
}
