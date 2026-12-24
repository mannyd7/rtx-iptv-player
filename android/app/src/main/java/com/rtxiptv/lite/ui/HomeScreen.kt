package com.rtxiptv.lite.ui

import androidx.compose.foundation.BorderStroke
import androidx.compose.foundation.background
import androidx.compose.foundation.clickable
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.ExperimentalLayoutApi
import androidx.compose.foundation.layout.FlowRow
import androidx.compose.foundation.layout.PaddingValues
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.Spacer
import androidx.compose.foundation.layout.aspectRatio
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.height
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.size
import androidx.compose.foundation.layout.width
import androidx.compose.foundation.lazy.LazyColumn
import androidx.compose.foundation.lazy.LazyRow
import androidx.compose.foundation.lazy.grid.GridCells
import androidx.compose.foundation.lazy.grid.LazyVerticalGrid
import androidx.compose.foundation.lazy.grid.items
import androidx.compose.foundation.lazy.items
import androidx.compose.foundation.rememberScrollState
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.foundation.verticalScroll
import androidx.compose.material.icons.Icons
import androidx.compose.material.icons.automirrored.filled.ArrowBack
import androidx.compose.material.icons.filled.ContentCopy
import androidx.compose.material.icons.filled.ContentPaste
import androidx.compose.material.icons.filled.Groups
import androidx.compose.material.icons.filled.LiveTv
import androidx.compose.material.icons.filled.Movie
import androidx.compose.material.icons.filled.PlayArrow
import androidx.compose.material.icons.filled.Refresh
import androidx.compose.material.icons.filled.Search
import androidx.compose.material.icons.filled.Settings
import androidx.compose.material.icons.filled.SystemUpdate
import androidx.compose.ui.text.AnnotatedString
import com.rtxiptv.lite.party.PartyConnectionState
import com.rtxiptv.lite.party.PartyRoomState
import androidx.compose.material3.Button
import androidx.compose.material3.ButtonDefaults
import androidx.compose.material3.Card
import androidx.compose.material3.CardDefaults
import androidx.compose.material3.CircularProgressIndicator
import androidx.compose.material3.FilterChip
import androidx.compose.material3.FilterChipDefaults
import androidx.compose.material3.HorizontalDivider
import androidx.compose.material3.Icon
import androidx.compose.material3.IconButton
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.NavigationBar
import androidx.compose.material3.NavigationBarItem
import androidx.compose.material3.NavigationBarItemDefaults
import androidx.compose.material3.OutlinedButton
import androidx.compose.material3.OutlinedTextField
import androidx.compose.material3.Scaffold
import androidx.compose.material3.Switch
import androidx.compose.material3.SwitchDefaults
import androidx.compose.material3.Text
import androidx.compose.material3.TextButton
import androidx.compose.runtime.Composable
import androidx.compose.runtime.LaunchedEffect
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableIntStateOf
import androidx.compose.runtime.mutableStateListOf
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.rememberCoroutineScope
import androidx.compose.runtime.saveable.rememberSaveable
import androidx.compose.runtime.setValue
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.draw.clip
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.layout.ContentScale
import androidx.compose.ui.platform.LocalClipboardManager
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.text.input.PasswordVisualTransformation
import androidx.compose.ui.text.style.TextOverflow
import androidx.compose.ui.unit.dp
import androidx.compose.ui.unit.sp
import coil.compose.AsyncImage
import com.rtxiptv.lite.BuildConfig
import com.rtxiptv.lite.data.UpscalerMode
import com.rtxiptv.lite.data.UserSettings
import com.rtxiptv.lite.iptv.IptvChannel
import com.rtxiptv.lite.iptv.M3uParser
import com.rtxiptv.lite.jellyfin.JellyfinApiClient
import com.rtxiptv.lite.jellyfin.JellyfinItem
import com.rtxiptv.lite.jellyfin.JellyfinLibrary
import com.rtxiptv.lite.jellyfin.JellyfinPlaybackInfo
import com.rtxiptv.lite.jellyfin.JellyfinPublicInfo
import com.rtxiptv.lite.ui.theme.BgBase
import com.rtxiptv.lite.ui.theme.BgCard
import com.rtxiptv.lite.ui.theme.BgPanel
import com.rtxiptv.lite.ui.theme.BorderSubtle
import com.rtxiptv.lite.ui.theme.DangerRed
import com.rtxiptv.lite.ui.theme.NvidiaGreen
import com.rtxiptv.lite.ui.theme.NvidiaGreenBright
import com.rtxiptv.lite.ui.theme.TextPrimary
import com.rtxiptv.lite.ui.theme.TextSecondary
import com.rtxiptv.lite.updater.AppUpdater
import kotlinx.coroutines.delay
import kotlinx.coroutines.launch

@Composable
fun HomeScreen(
    settings: UserSettings,
    partyState: PartyRoomState,
    jellyfinClient: JellyfinApiClient,
    updateStatusMessage: String,
    isCheckingUpdate: Boolean,
    isStartingHost: Boolean,
    onJoinWatchParty: (inviteLink: String, nickname: String, password: String) -> Unit,
    onStartHostWatchParty: (nickname: String, password: String, allowAnyone: Boolean, allowGuestStream: Boolean) -> Unit,
    onOpenHostedPlayer: () -> Unit,
    onEndHostedParty: () -> Unit,
    onCopyInviteLink: (String) -> Unit,
    onPlayDirectStream: (url: String, title: String) -> Unit,
    onPlayJellyfinItem: (JellyfinPlaybackInfo) -> Unit,
    onSaveNickname: (String) -> Unit,
    onUpdateVideoSettings: (Boolean, UpscalerMode, Boolean) -> Unit,
    onUpdateFullscreenToasts: (Boolean) -> Unit,
    onSaveJellyfinSession: (serverUrl: String, serverName: String, userId: String, username: String, token: String, deviceId: String) -> Unit,
    onSignOutJellyfin: () -> Unit,
    onEnsureDeviceId: suspend () -> String,
    onSaveM3uUrl: (String) -> Unit,
    onUpdateGitHubRepo: (String) -> Unit,
    onUpdateRelayUrl: (String) -> Unit,
    onCheckUpdatesNow: () -> Unit
) {
    var selectedTab by rememberSaveable { mutableIntStateOf(0) }

    Scaffold(
        containerColor = BgBase,
        bottomBar = {
            NavigationBar(
                containerColor = BgPanel,
                tonalElevation = 0.dp
            ) {
                val navColors = NavigationBarItemDefaults.colors(
                    selectedIconColor = Color(0xFF0A0D06),
                    selectedTextColor = NvidiaGreenBright,
                    indicatorColor = NvidiaGreen,
                    unselectedIconColor = TextSecondary,
                    unselectedTextColor = TextSecondary
                )
                NavigationBarItem(
                    selected = selectedTab == 0,
                    onClick = { selectedTab = 0 },
                    icon = { Icon(Icons.Default.Groups, contentDescription = "Party") },
                    label = { Text("Watch Party", maxLines = 1) },
                    colors = navColors
                )
                NavigationBarItem(
                    selected = selectedTab == 1,
                    onClick = { selectedTab = 1 },
                    icon = { Icon(Icons.Default.Movie, contentDescription = "Jellyfin") },
                    label = { Text("Jellyfin", maxLines = 1) },
                    colors = navColors
                )
                NavigationBarItem(
                    selected = selectedTab == 2,
                    onClick = { selectedTab = 2 },
                    icon = { Icon(Icons.Default.LiveTv, contentDescription = "IPTV") },
                    label = { Text("Streams", maxLines = 1) },
                    colors = navColors
                )
                NavigationBarItem(
                    selected = selectedTab == 3,
                    onClick = { selectedTab = 3 },
                    icon = { Icon(Icons.Default.Settings, contentDescription = "Settings") },
                    label = { Text("Enhance", maxLines = 1) },
                    colors = navColors
                )
            }
        }
    ) { innerPadding ->
        Column(
            modifier = Modifier
                .fillMaxSize()
                .padding(innerPadding)
        ) {
            // Persistent Live Hosting Banner across all tabs so Host can pick Jellyfin/IPTV media anytime
            if (partyState.isHost && partyState.roomCode.isNotBlank()) {
                Card(
                    colors = CardDefaults.cardColors(containerColor = Color(0xFF1A2D08)),
                    border = BorderStroke(1.dp, NvidiaGreen),
                    shape = RoundedCornerShape(0.dp),
                    modifier = Modifier.fillMaxWidth()
                ) {
                    Row(
                        modifier = Modifier.padding(horizontal = 12.dp, vertical = 8.dp),
                        verticalAlignment = Alignment.CenterVertically,
                        horizontalArrangement = Arrangement.spacedBy(8.dp)
                    ) {
                        Column(modifier = Modifier.weight(1f)) {
                            Text(
                                text = "● HOSTING ROOM ${partyState.roomCode} (${partyState.members.size} online)",
                                color = NvidiaGreenBright,
                                fontWeight = FontWeight.Bold,
                                fontSize = 12.sp
                            )
                            Text(
                                text = if (partyState.roomPassword.isNotBlank())
                                    "PW: ${partyState.roomPassword} • Pick Jellyfin or Stream to play for all"
                                else "Open room • Pick Jellyfin or Stream to play for all",
                                color = TextPrimary,
                                fontSize = 11.sp,
                                maxLines = 1,
                                overflow = TextOverflow.Ellipsis
                            )
                        }
                        TextButton(onClick = { onCopyInviteLink(partyState.inviteUrl) }) {
                            Text("Copy Link", color = NvidiaGreenBright, fontWeight = FontWeight.Bold, fontSize = 12.sp)
                        }
                        TextButton(onClick = onOpenHostedPlayer) {
                            Text("Room", color = TextPrimary, fontSize = 12.sp)
                        }
                        TextButton(onClick = onEndHostedParty) {
                            Text("End", color = DangerRed, fontSize = 12.sp)
                        }
                    }
                }
            }

            Box(modifier = Modifier.fillMaxWidth().weight(1f)) {
                when (selectedTab) {
                    0 -> WatchPartyTab(
                        settings = settings,
                        partyState = partyState,
                        isStartingHost = isStartingHost,
                        onJoinWatchParty = onJoinWatchParty,
                        onStartHostWatchParty = onStartHostWatchParty,
                        onCopyInviteLink = onCopyInviteLink,
                        onOpenHostedPlayer = onOpenHostedPlayer,
                        onEndHostedParty = onEndHostedParty,
                        onSaveNickname = onSaveNickname
                    )
                    1 -> JellyfinTab(
                        settings = settings,
                        jellyfinClient = jellyfinClient,
                        onPlayJellyfinItem = onPlayJellyfinItem,
                        onSaveSession = onSaveJellyfinSession,
                        onSignOut = onSignOutJellyfin,
                        onEnsureDeviceId = onEnsureDeviceId
                    )
                    2 -> StreamsTab(
                        settings = settings,
                        onPlayDirectStream = onPlayDirectStream,
                        onSaveM3uUrl = onSaveM3uUrl
                    )
                    3 -> SettingsAndEnhanceTab(
                        settings = settings,
                        updateStatusMessage = updateStatusMessage,
                        isCheckingUpdate = isCheckingUpdate,
                        onUpdateVideoSettings = onUpdateVideoSettings,
                        onUpdateFullscreenToasts = onUpdateFullscreenToasts,
                        onUpdateGitHubRepo = onUpdateGitHubRepo,
                        onUpdateRelayUrl = onUpdateRelayUrl,
                        onCheckUpdatesNow = onCheckUpdatesNow
                    )
                }
            }
        }
    }
}

@Composable
private fun WatchPartyTab(
    settings: UserSettings,
    partyState: PartyRoomState,
    isStartingHost: Boolean,
    onJoinWatchParty: (String, String, String) -> Unit,
    onStartHostWatchParty: (String, String, Boolean, Boolean) -> Unit,
    onCopyInviteLink: (String) -> Unit,
    onOpenHostedPlayer: () -> Unit,
    onEndHostedParty: () -> Unit,
    onSaveNickname: (String) -> Unit
) {
    val clipboard = LocalClipboardManager.current
    var partyMode by rememberSaveable { mutableIntStateOf(0) } // 0 = Join, 1 = Host
    var inviteInput by rememberSaveable { mutableStateOf(settings.lastPartyLink) }
    var nickInput by rememberSaveable(settings.nickname) { mutableStateOf(settings.nickname) }
    var passwordInput by rememberSaveable { mutableStateOf("") }
    var hostPasswordInput by rememberSaveable(settings.hostRoomPassword) { mutableStateOf(settings.hostRoomPassword) }
    var hostAllowAnyone by rememberSaveable(settings.hostAllowAnyoneControl) { mutableStateOf(settings.hostAllowAnyoneControl) }
    var hostAllowGuestStream by rememberSaveable(settings.hostAllowGuestStream) { mutableStateOf(settings.hostAllowGuestStream) }
    var errorMsg by remember { mutableStateOf<String?>(null) }

    Column(
        modifier = Modifier
            .fillMaxSize()
            .verticalScroll(rememberScrollState())
            .padding(16.dp),
        verticalArrangement = Arrangement.spacedBy(14.dp)
    ) {
        // Brand Header
        Row(verticalAlignment = Alignment.CenterVertically) {
            Box(
                modifier = Modifier
                    .size(10.dp)
                    .clip(RoundedCornerShape(5.dp))
                    .background(NvidiaGreen)
            )
            Spacer(Modifier.width(8.dp))
            Text(
                text = "RTX IPTV LITE",
                color = NvidiaGreenBright,
                fontWeight = FontWeight.Bold,
                fontSize = 13.sp,
                letterSpacing = 1.sp
            )
            Spacer(Modifier.weight(1f))
            Text(
                text = "v${BuildConfig.VERSION_NAME}",
                color = TextSecondary,
                fontSize = 12.sp
            )
        }

        // Join | Host Mode Switcher
        Row(horizontalArrangement = Arrangement.spacedBy(8.dp)) {
            FilterChip(
                selected = partyMode == 0,
                onClick = { partyMode = 0; errorMsg = null },
                label = { Text("Join Watch Party", fontWeight = FontWeight.SemiBold) },
                colors = FilterChipDefaults.filterChipColors(
                    selectedContainerColor = Color(0xFF203308),
                    selectedLabelColor = NvidiaGreenBright
                )
            )
            FilterChip(
                selected = partyMode == 1,
                onClick = { partyMode = 1; errorMsg = null },
                label = { Text("Host From Phone", fontWeight = FontWeight.SemiBold) },
                colors = FilterChipDefaults.filterChipColors(
                    selectedContainerColor = Color(0xFF203308),
                    selectedLabelColor = NvidiaGreenBright
                )
            )
        }

        if (partyMode == 1) {
            Card(
                colors = CardDefaults.cardColors(containerColor = BgPanel),
                border = BorderStroke(1.dp, BorderSubtle),
                shape = RoundedCornerShape(14.dp)
            ) {
                Column(
                    modifier = Modifier.padding(16.dp),
                    verticalArrangement = Arrangement.spacedBy(12.dp)
                ) {
                    Text("Host Internet Watch Party", color = TextPrimary, fontWeight = FontWeight.Bold, fontSize = 17.sp)
                    Text(
                        "Friends on Windows PC, Android, and iPhone Safari can join over Wi-Fi or 5G using your Discord link + password.",
                        color = TextSecondary,
                        fontSize = 12.5.sp
                    )

                    OutlinedTextField(
                        value = nickInput,
                        onValueChange = { nickInput = it },
                        label = { Text("Host Display Name") },
                        singleLine = true,
                        modifier = Modifier.fillMaxWidth()
                    )

                    Row(horizontalArrangement = Arrangement.spacedBy(8.dp), verticalAlignment = Alignment.CenterVertically) {
                        OutlinedTextField(
                            value = hostPasswordInput,
                            onValueChange = { hostPasswordInput = it },
                            label = { Text("Room Password (recommended)") },
                            singleLine = true,
                            modifier = Modifier.weight(1f)
                        )
                        OutlinedButton(
                            onClick = {
                                val chars = "ABCDEFGHJKLMNPQRSTUVWXYZ23456789"
                                hostPasswordInput = (1..6).map { chars.random() }.joinToString("")
                            },
                            modifier = Modifier.height(52.dp)
                        ) {
                            Text("Generate")
                        }
                    }

                    Row(verticalAlignment = Alignment.CenterVertically) {
                        Column(modifier = Modifier.weight(1f)) {
                            Text("Allow anyone to control playback", color = TextPrimary, fontSize = 13.5.sp)
                            Text("Off = Host-only Play / Pause / Seek", color = TextSecondary, fontSize = 11.5.sp)
                        }
                        Switch(
                            checked = hostAllowAnyone,
                            onCheckedChange = { hostAllowAnyone = it },
                            colors = SwitchDefaults.colors(checkedThumbColor = Color(0xFF0A0D06), checkedTrackColor = NvidiaGreen)
                        )
                    }

                    Row(verticalAlignment = Alignment.CenterVertically) {
                        Column(modifier = Modifier.weight(1f)) {
                            Text("Allow guest stream link (iPhone Safari)", color = TextPrimary, fontSize = 13.5.sp)
                            Text("Lets iPhone & friends without Jellyfin login watch active item", color = TextSecondary, fontSize = 11.5.sp)
                        }
                        Switch(
                            checked = hostAllowGuestStream,
                            onCheckedChange = { hostAllowGuestStream = it },
                            colors = SwitchDefaults.colors(checkedThumbColor = Color(0xFF0A0D06), checkedTrackColor = NvidiaGreen)
                        )
                    }

                    if (settings.effectiveRelayUrl.isBlank()) {
                        Text(
                            "Set your Watch Party Relay URL in the Enhance tab first.",
                            color = DangerRed,
                            fontSize = 12.sp
                        )
                    }

                    if (partyState.isHost && partyState.roomCode.isNotBlank()) {
                        Row(horizontalArrangement = Arrangement.spacedBy(8.dp)) {
                            Button(
                                onClick = { onCopyInviteLink(partyState.inviteUrl) },
                                colors = ButtonDefaults.buttonColors(containerColor = NvidiaGreen, contentColor = Color(0xFF0A0D06)),
                                modifier = Modifier.weight(1f).height(46.dp)
                            ) {
                                Icon(Icons.Default.ContentCopy, contentDescription = null, modifier = Modifier.size(18.dp))
                                Spacer(Modifier.width(6.dp))
                                Text("Copy Discord Link", fontWeight = FontWeight.Bold)
                            }
                            OutlinedButton(
                                onClick = onOpenHostedPlayer,
                                modifier = Modifier.height(46.dp)
                            ) {
                                Text("Open Room")
                            }
                            OutlinedButton(
                                onClick = onEndHostedParty,
                                border = BorderStroke(1.dp, DangerRed),
                                modifier = Modifier.height(46.dp)
                            ) {
                                Text("End", color = DangerRed)
                            }
                        }
                    } else {
                        Button(
                            enabled = !isStartingHost && settings.effectiveRelayUrl.isNotBlank(),
                            onClick = {
                                val cleanNick = nickInput.trim().ifBlank { "Host" }
                                onSaveNickname(cleanNick)
                                onStartHostWatchParty(cleanNick, hostPasswordInput.trim(), hostAllowAnyone, hostAllowGuestStream)
                            },
                            colors = ButtonDefaults.buttonColors(containerColor = NvidiaGreen, contentColor = Color(0xFF0A0D06)),
                            modifier = Modifier.fillMaxWidth().height(48.dp)
                        ) {
                            if (isStartingHost) {
                                CircularProgressIndicator(modifier = Modifier.size(18.dp), strokeWidth = 2.dp, color = Color(0xFF0A0D06))
                                Spacer(Modifier.width(8.dp))
                            }
                            Text("▶ Start Hosting & Copy Discord Link", fontWeight = FontWeight.Bold)
                        }
                    }
                }
            }
        } else {
        Text(
            text = "Join Watch Party",
            style = MaterialTheme.typography.headlineSmall,
            fontWeight = FontWeight.Bold,
            color = TextPrimary
        )

        Card(
            colors = CardDefaults.cardColors(containerColor = BgPanel),
            border = BorderStroke(1.dp, BorderSubtle),
            shape = RoundedCornerShape(14.dp)
        ) {
            Column(
                modifier = Modifier.padding(16.dp),
                verticalArrangement = Arrangement.spacedBy(12.dp)
            ) {
                OutlinedTextField(
                    value = nickInput,
                    onValueChange = { nickInput = it },
                    label = { Text("Your Nickname in Chat") },
                    singleLine = true,
                    modifier = Modifier.fillMaxWidth()
                )

                OutlinedTextField(
                    value = inviteInput,
                    onValueChange = {
                        inviteInput = it
                        errorMsg = null
                    },
                    label = { Text("Discord Invite Link or rtxiptv:// URL") },
                    placeholder = { Text("https://.../join/ABC123") },
                    singleLine = true,
                    trailingIcon = {
                        IconButton(onClick = {
                            val clip = clipboard.getText()?.text?.trim().orEmpty()
                            if (clip.isNotBlank()) {
                                inviteInput = clip
                                errorMsg = null
                            }
                        }) {
                            Icon(Icons.Default.ContentPaste, contentDescription = "Paste", tint = NvidiaGreenBright)
                        }
                    },
                    modifier = Modifier.fillMaxWidth()
                )

                OutlinedTextField(
                    value = passwordInput,
                    onValueChange = { passwordInput = it },
                    label = { Text("Room Password (if required by Host)") },
                    singleLine = true,
                    visualTransformation = PasswordVisualTransformation(),
                    modifier = Modifier.fillMaxWidth()
                )

                if (!errorMsg.isNullOrBlank()) {
                    Text(errorMsg!!, color = DangerRed, fontSize = 12.sp)
                }

                Row(horizontalArrangement = Arrangement.spacedBy(10.dp)) {
                    Button(
                        onClick = {
                            val cleanNick = nickInput.trim().ifBlank { "Android" }
                            onSaveNickname(cleanNick)
                            if (inviteInput.isBlank()) {
                                errorMsg = "Paste a Watch Party invite link first."
                            } else {
                                onJoinWatchParty(inviteInput.trim(), cleanNick, passwordInput.trim())
                            }
                        },
                        colors = ButtonDefaults.buttonColors(containerColor = NvidiaGreen, contentColor = Color(0xFF0A0D06)),
                        modifier = Modifier.weight(1f).height(46.dp)
                    ) {
                        Icon(Icons.Default.PlayArrow, contentDescription = null)
                        Spacer(Modifier.width(6.dp))
                        Text("Join Party", fontWeight = FontWeight.Bold)
                    }

                    OutlinedButton(
                        onClick = {
                            val clip = clipboard.getText()?.text?.trim().orEmpty()
                            if (clip.isBlank()) {
                                errorMsg = "Clipboard is empty."
                            } else {
                                inviteInput = clip
                                val cleanNick = nickInput.trim().ifBlank { "Android" }
                                onSaveNickname(cleanNick)
                                onJoinWatchParty(clip, cleanNick, passwordInput.trim())
                            }
                        },
                        border = BorderStroke(1.dp, NvidiaGreen),
                        modifier = Modifier.height(46.dp)
                    ) {
                        Icon(Icons.Default.ContentPaste, contentDescription = null, tint = NvidiaGreenBright, modifier = Modifier.size(18.dp))
                        Spacer(Modifier.width(6.dp))
                        Text("Paste & Join", color = NvidiaGreenBright)
                    }
                }
            }
        }
        }

        // Active GPU Enhancements Summary Pill
        Card(
            colors = CardDefaults.cardColors(containerColor = BgCard),
            border = BorderStroke(1.dp, BorderSubtle),
            shape = RoundedCornerShape(12.dp)
        ) {
            Column(modifier = Modifier.padding(14.dp), verticalArrangement = Arrangement.spacedBy(4.dp)) {
                Text("ACTIVE MOBILE GPU PIPELINE", color = NvidiaGreenBright, fontSize = 11.sp, fontWeight = FontWeight.Bold)
                Text(
                    text = buildList {
                        add(if (settings.smoothMotion60fps) "60FPS Smooth Motion ON" else "Native FPS")
                        add("Upscaler: ${settings.upscalerMode.shortLabel}")
                        add(if (settings.autoHdrEnabled) "Auto HDR ON" else "Auto HDR Off")
                    }.joinToString("  •  "),
                    color = TextPrimary,
                    fontSize = 13.sp
                )
                Text(
                    "Plays PC Host local files, Jellyfin (direct or proxied), YouTube, and IPTV in sync with live chat.",
                    color = TextSecondary,
                    fontSize = 12.sp
                )
            }
        }

        if (settings.recentPartyLinks.isNotEmpty()) {
            Text("Recent Watch Parties", color = TextSecondary, fontSize = 13.sp, fontWeight = FontWeight.SemiBold)
            settings.recentPartyLinks.forEach { link ->
                Card(
                    colors = CardDefaults.cardColors(containerColor = BgPanel),
                    border = BorderStroke(1.dp, BorderSubtle),
                    modifier = Modifier
                        .fillMaxWidth()
                        .clickable {
                            inviteInput = link
                            onJoinWatchParty(link, nickInput.trim().ifBlank { "Android" }, passwordInput.trim())
                        }
                ) {
                    Row(
                        modifier = Modifier.padding(12.dp),
                        verticalAlignment = Alignment.CenterVertically
                    ) {
                        Text(
                            text = link,
                            color = TextPrimary,
                            fontSize = 12.5.sp,
                            maxLines = 1,
                            overflow = TextOverflow.Ellipsis,
                            modifier = Modifier.weight(1f)
                        )
                        Spacer(Modifier.width(8.dp))
                        Text("Join", color = NvidiaGreenBright, fontWeight = FontWeight.Bold, fontSize = 12.sp)
                    }
                }
            }
        }
    }
}

@Composable
private fun JellyfinTab(
    settings: UserSettings,
    jellyfinClient: JellyfinApiClient,
    onPlayJellyfinItem: (JellyfinPlaybackInfo) -> Unit,
    onSaveSession: (String, String, String, String, String, String) -> Unit,
    onSignOut: () -> Unit,
    onEnsureDeviceId: suspend () -> String
) {
    val scope = rememberCoroutineScope()

    if (!settings.isJellyfinSignedIn) {
        var serverInput by rememberSaveable { mutableStateOf(settings.jellyfinServerUrl) }
        var username by rememberSaveable { mutableStateOf(settings.jellyfinUsername) }
        var password by remember { mutableStateOf("") }
        var statusText by remember { mutableStateOf("Enter your Jellyfin server URL (e.g. https://jellyfin.example.com).") }
        var publicInfo by remember { mutableStateOf<JellyfinPublicInfo?>(null) }
        var qcCode by remember { mutableStateOf<String?>(null) }
        var isBusy by remember { mutableStateOf(false) }

        Column(
            modifier = Modifier
                .fillMaxSize()
                .verticalScroll(rememberScrollState())
                .padding(16.dp),
            verticalArrangement = Arrangement.spacedBy(12.dp)
        ) {
            Text("Connect to Jellyfin", style = MaterialTheme.typography.headlineSmall, fontWeight = FontWeight.Bold)
            Card(
                colors = CardDefaults.cardColors(containerColor = BgPanel),
                border = BorderStroke(1.dp, BorderSubtle),
                shape = RoundedCornerShape(14.dp)
            ) {
                Column(modifier = Modifier.padding(16.dp), verticalArrangement = Arrangement.spacedBy(10.dp)) {
                    OutlinedTextField(
                        value = serverInput,
                        onValueChange = {
                            serverInput = it
                            publicInfo = null
                        },
                        label = { Text("Jellyfin Server URL") },
                        placeholder = { Text("https://jellyfin.example.com") },
                        singleLine = true,
                        modifier = Modifier.fillMaxWidth()
                    )

                    Row(horizontalArrangement = Arrangement.spacedBy(8.dp)) {
                        OutlinedButton(
                            enabled = !isBusy && serverInput.isNotBlank(),
                            onClick = {
                                scope.launch {
                                    isBusy = true
                                    statusText = "Contacting server..."
                                    runCatching { jellyfinClient.getPublicInfo(serverInput) }
                                        .onSuccess { info ->
                                            publicInfo = info
                                            serverInput = info.baseUrl
                                            statusText = "Connected to ${info.serverName} (v${info.version})" +
                                                if (info.quickConnectEnabled) " • Quick Connect enabled" else ""
                                        }
                                        .onFailure { statusText = "Failed: ${it.message}" }
                                    isBusy = false
                                }
                            }
                        ) {
                            Text("Test Server")
                        }

                        if (publicInfo?.quickConnectEnabled == true || serverInput.isNotBlank()) {
                            Button(
                                enabled = !isBusy && serverInput.isNotBlank(),
                                colors = ButtonDefaults.buttonColors(containerColor = NvidiaGreen, contentColor = Color(0xFF0A0D06)),
                                onClick = {
                                    scope.launch {
                                        isBusy = true
                                        qcCode = null
                                        statusText = "Starting Quick Connect..."
                                        runCatching {
                                            val info = publicInfo ?: jellyfinClient.getPublicInfo(serverInput)
                                            publicInfo = info
                                            val devId = onEnsureDeviceId()
                                            val qc = jellyfinClient.initiateQuickConnect(info.baseUrl, devId)
                                            qcCode = qc.code
                                            statusText = "Approve code ${qc.code} in Jellyfin Dashboard -> Quick Connect"
                                            repeat(72) {
                                                delay(2500)
                                                val auth = runCatching {
                                                    jellyfinClient.pollQuickConnect(info.baseUrl, qc.secret, devId)
                                                }.getOrNull()
                                                if (auth != null) {
                                                    onSaveSession(info.baseUrl, info.serverName, auth.userId, auth.username, auth.accessToken, devId)
                                                    return@runCatching
                                                }
                                            }
                                            statusText = "Quick Connect timed out. Try again."
                                        }.onFailure { statusText = "Quick Connect error: ${it.message}" }
                                        isBusy = false
                                    }
                                }
                            ) {
                                Text("Quick Connect", fontWeight = FontWeight.Bold)
                            }
                        }
                    }

                    if (!qcCode.isNullOrBlank()) {
                        Card(
                            colors = CardDefaults.cardColors(containerColor = Color(0xFF203308)),
                            border = BorderStroke(1.dp, NvidiaGreen),
                            modifier = Modifier.fillMaxWidth()
                        ) {
                            Column(
                                modifier = Modifier.padding(14.dp).fillMaxWidth(),
                                horizontalAlignment = Alignment.CenterHorizontally
                            ) {
                                Text("QUICK CONNECT CODE", color = NvidiaGreenBright, fontSize = 11.sp, fontWeight = FontWeight.Bold)
                                Text(qcCode!!, color = TextPrimary, fontSize = 30.sp, fontWeight = FontWeight.ExtraBold, letterSpacing = 4.sp)
                            }
                        }
                    }

                    HorizontalDivider(color = BorderSubtle)

                    OutlinedTextField(
                        value = username,
                        onValueChange = { username = it },
                        label = { Text("Username") },
                        singleLine = true,
                        modifier = Modifier.fillMaxWidth()
                    )
                    OutlinedTextField(
                        value = password,
                        onValueChange = { password = it },
                        label = { Text("Password") },
                        singleLine = true,
                        visualTransformation = PasswordVisualTransformation(),
                        modifier = Modifier.fillMaxWidth()
                    )

                    Button(
                        enabled = !isBusy && serverInput.isNotBlank() && username.isNotBlank(),
                        onClick = {
                            scope.launch {
                                isBusy = true
                                statusText = "Signing in..."
                                runCatching {
                                    val info = publicInfo ?: jellyfinClient.getPublicInfo(serverInput)
                                    val devId = onEnsureDeviceId()
                                    val auth = jellyfinClient.authenticateByName(info.baseUrl, username.trim(), password, devId)
                                    onSaveSession(info.baseUrl, info.serverName, auth.userId, auth.username, auth.accessToken, devId)
                                }.onFailure { statusText = "Sign-in failed: ${it.message}" }
                                isBusy = false
                            }
                        },
                        colors = ButtonDefaults.buttonColors(containerColor = NvidiaGreen, contentColor = Color(0xFF0A0D06)),
                        modifier = Modifier.fillMaxWidth().height(44.dp)
                    ) {
                        Text("Sign In with Password", fontWeight = FontWeight.Bold)
                    }

                    Text(statusText, color = TextSecondary, fontSize = 12.sp)
                }
            }
        }
        return
    }

    // Signed-in Jellyfin Library Browser
    var libraries by remember { mutableStateOf<List<JellyfinLibrary>>(emptyList()) }
    var activeLibId by remember { mutableStateOf("__resume__") }
    var searchQuery by remember { mutableStateOf("") }
    var items by remember { mutableStateOf<List<JellyfinItem>>(emptyList()) }
    val navStack = remember { mutableStateListOf<Pair<String, String>>() } // parentId -> title
    var loading by remember { mutableStateOf(false) }
    var errText by remember { mutableStateOf<String?>(null) }

    fun loadItems(parentId: String, query: String? = null) {
        scope.launch {
            loading = true
            errText = null
            runCatching {
                jellyfinClient.getLibraryItems(
                    settings.jellyfinServerUrl,
                    settings.jellyfinUserId,
                    settings.jellyfinAccessToken,
                    settings.jellyfinDeviceId,
                    parentId,
                    query
                )
            }.onSuccess { items = it }
                .onFailure { errText = it.message }
            loading = false
        }
    }

    LaunchedEffect(settings.jellyfinUserId) {
        runCatching {
            jellyfinClient.getLibraries(
                settings.jellyfinServerUrl,
                settings.jellyfinUserId,
                settings.jellyfinAccessToken,
                settings.jellyfinDeviceId
            )
        }.onSuccess {
            libraries = it
            loadItems("__resume__")
        }.onFailure { errText = it.message }
    }

    Column(modifier = Modifier.fillMaxSize().padding(12.dp)) {
        Row(verticalAlignment = Alignment.CenterVertically) {
            if (navStack.isNotEmpty()) {
                IconButton(onClick = {
                    navStack.removeAt(navStack.lastIndex)
                    val parent = navStack.lastOrNull()?.first ?: activeLibId
                    loadItems(parent)
                }) {
                    Icon(Icons.AutoMirrored.Filled.ArrowBack, contentDescription = "Back")
                }
            }
            Column(modifier = Modifier.weight(1f)) {
                Text(
                    navStack.lastOrNull()?.second ?: settings.jellyfinServerName.ifBlank { "Jellyfin" },
                    fontWeight = FontWeight.Bold,
                    fontSize = 17.sp,
                    maxLines = 1,
                    overflow = TextOverflow.Ellipsis
                )
                Text("Signed in as ${settings.jellyfinUsername}", color = TextSecondary, fontSize = 11.5.sp)
            }
            TextButton(onClick = onSignOut) {
                Text("Sign Out", color = DangerRed, fontSize = 12.sp)
            }
        }

        OutlinedTextField(
            value = searchQuery,
            onValueChange = { searchQuery = it },
            placeholder = { Text("Search movies & shows...") },
            singleLine = true,
            trailingIcon = {
                IconButton(onClick = {
                    navStack.clear()
                    loadItems(activeLibId, searchQuery.ifBlank { null })
                }) {
                    Icon(Icons.Default.Search, contentDescription = "Search")
                }
            },
            modifier = Modifier.fillMaxWidth().padding(vertical = 6.dp)
        )

        if (libraries.isNotEmpty() && navStack.isEmpty()) {
            LazyRow(
                horizontalArrangement = Arrangement.spacedBy(8.dp),
                modifier = Modifier.padding(bottom = 8.dp)
            ) {
                items(libraries) { lib ->
                    FilterChip(
                        selected = activeLibId == lib.id,
                        onClick = {
                            activeLibId = lib.id
                            searchQuery = ""
                            loadItems(lib.id)
                        },
                        label = { Text(lib.name) },
                        colors = FilterChipDefaults.filterChipColors(
                            selectedContainerColor = Color(0xFF203308),
                            selectedLabelColor = NvidiaGreenBright
                        )
                    )
                }
            }
        }

        if (!errText.isNullOrBlank()) {
            Text(errText!!, color = DangerRed, fontSize = 12.sp, modifier = Modifier.padding(4.dp))
        }

        if (loading) {
            Box(Modifier.fillMaxSize(), contentAlignment = Alignment.Center) {
                CircularProgressIndicator(color = NvidiaGreen)
            }
        } else {
            LazyVerticalGrid(
                columns = GridCells.Adaptive(minSize = 140.dp),
                contentPadding = PaddingValues(4.dp),
                verticalArrangement = Arrangement.spacedBy(10.dp),
                horizontalArrangement = Arrangement.spacedBy(10.dp),
                modifier = Modifier.fillMaxSize()
            ) {
                items(items, key = { it.id }) { item ->
                    Card(
                        colors = CardDefaults.cardColors(containerColor = BgPanel),
                        border = BorderStroke(1.dp, BorderSubtle),
                        modifier = Modifier.clickable {
                            if (item.isContainer) {
                                navStack.add(item.id to item.name)
                                loadItems(item.id)
                            } else if (item.isPlayable) {
                                scope.launch {
                                    loading = true
                                    runCatching {
                                        jellyfinClient.resolveDirectPlay(
                                            settings.jellyfinServerUrl,
                                            settings.jellyfinUserId,
                                            settings.jellyfinAccessToken,
                                            settings.jellyfinDeviceId,
                                            item.id,
                                            item.displayTitle
                                        )
                                    }.onSuccess { onPlayJellyfinItem(it) }
                                        .onFailure { errText = it.message }
                                    loading = false
                                }
                            }
                        }
                    ) {
                        Column {
                            Box(
                                modifier = Modifier
                                    .fillMaxWidth()
                                    .aspectRatio(0.68f)
                                    .background(BgCard),
                                contentAlignment = Alignment.Center
                            ) {
                                if (!item.posterUrl.isNullOrBlank()) {
                                    AsyncImage(
                                        model = item.posterUrl,
                                        contentDescription = item.displayTitle,
                                        contentScale = ContentScale.Crop,
                                        modifier = Modifier.fillMaxSize()
                                    )
                                } else {
                                    Icon(Icons.Default.Movie, contentDescription = null, tint = TextSecondary)
                                }
                            }
                            Column(modifier = Modifier.padding(8.dp)) {
                                Text(
                                    item.displayTitle,
                                    color = TextPrimary,
                                    fontWeight = FontWeight.SemiBold,
                                    fontSize = 12.5.sp,
                                    maxLines = 1,
                                    overflow = TextOverflow.Ellipsis
                                )
                                if (item.subtitle.isNotBlank()) {
                                    Text(
                                        item.subtitle,
                                        color = TextSecondary,
                                        fontSize = 11.sp,
                                        maxLines = 1,
                                        overflow = TextOverflow.Ellipsis
                                    )
                                }
                            }
                        }
                    }
                }
            }
        }
    }
}

@Composable
private fun StreamsTab(
    settings: UserSettings,
    onPlayDirectStream: (String, String) -> Unit,
    onSaveM3uUrl: (String) -> Unit
) {
    val scope = rememberCoroutineScope()
    var directUrl by rememberSaveable { mutableStateOf("") }
    var m3uUrl by rememberSaveable { mutableStateOf(settings.savedM3uUrl) }
    var filterText by remember { mutableStateOf("") }
    var channels by remember { mutableStateOf<List<IptvChannel>>(emptyList()) }
    var status by remember { mutableStateOf("") }
    var loading by remember { mutableStateOf(false) }

    val filtered = remember(channels, filterText) {
        if (filterText.isBlank()) channels
        else channels.filter {
            it.name.contains(filterText, ignoreCase = true) ||
                it.group.contains(filterText, ignoreCase = true)
        }
    }

    Column(
        modifier = Modifier.fillMaxSize().padding(16.dp),
        verticalArrangement = Arrangement.spacedBy(10.dp)
    ) {
        Text("Direct Stream & IPTV", style = MaterialTheme.typography.headlineSmall, fontWeight = FontWeight.Bold)

        Row(horizontalArrangement = Arrangement.spacedBy(8.dp), verticalAlignment = Alignment.CenterVertically) {
            OutlinedTextField(
                value = directUrl,
                onValueChange = { directUrl = it },
                label = { Text("Direct Stream URL (HLS / HTTP / RTSP)") },
                singleLine = true,
                modifier = Modifier.weight(1f)
            )
            Button(
                enabled = directUrl.isNotBlank(),
                onClick = { onPlayDirectStream(directUrl.trim(), directUrl.trim()) },
                colors = ButtonDefaults.buttonColors(containerColor = NvidiaGreen, contentColor = Color(0xFF0A0D06)),
                modifier = Modifier.height(52.dp)
            ) {
                Icon(Icons.Default.PlayArrow, contentDescription = "Play")
            }
        }

        Row(horizontalArrangement = Arrangement.spacedBy(8.dp), verticalAlignment = Alignment.CenterVertically) {
            OutlinedTextField(
                value = m3uUrl,
                onValueChange = { m3uUrl = it },
                label = { Text("M3U / M3U8 Playlist URL") },
                singleLine = true,
                modifier = Modifier.weight(1f)
            )
            OutlinedButton(
                enabled = !loading && m3uUrl.isNotBlank(),
                onClick = {
                    scope.launch {
                        loading = true
                        status = "Loading playlist..."
                        onSaveM3uUrl(m3uUrl)
                        runCatching { M3uParser.fetchAndParse(m3uUrl) }
                            .onSuccess {
                                channels = it
                                status = "Loaded ${it.size} channels"
                            }
                            .onFailure { status = "Playlist error: ${it.message}" }
                        loading = false
                    }
                },
                modifier = Modifier.height(52.dp)
            ) {
                Icon(Icons.Default.Refresh, contentDescription = "Load")
            }
        }

        if (status.isNotBlank()) {
            Text(status, color = TextSecondary, fontSize = 12.sp)
        }

        if (channels.isNotEmpty()) {
            OutlinedTextField(
                value = filterText,
                onValueChange = { filterText = it },
                placeholder = { Text("Filter channels...") },
                singleLine = true,
                modifier = Modifier.fillMaxWidth()
            )
            LazyColumn(
                modifier = Modifier.fillMaxSize(),
                verticalArrangement = Arrangement.spacedBy(6.dp)
            ) {
                items(filtered) { ch ->
                    Card(
                        colors = CardDefaults.cardColors(containerColor = BgPanel),
                        border = BorderStroke(1.dp, BorderSubtle),
                        modifier = Modifier
                            .fillMaxWidth()
                            .clickable { onPlayDirectStream(ch.url, ch.name) }
                    ) {
                        Row(
                            modifier = Modifier.padding(12.dp),
                            verticalAlignment = Alignment.CenterVertically
                        ) {
                            Column(modifier = Modifier.weight(1f)) {
                                Text(ch.name, color = TextPrimary, fontWeight = FontWeight.SemiBold, maxLines = 1, overflow = TextOverflow.Ellipsis)
                                Text(ch.group, color = TextSecondary, fontSize = 11.sp, maxLines = 1)
                            }
                            Icon(Icons.Default.PlayArrow, contentDescription = null, tint = NvidiaGreenBright)
                        }
                    }
                }
            }
        }
    }
}

@OptIn(ExperimentalLayoutApi::class)
@Composable
private fun SettingsAndEnhanceTab(
    settings: UserSettings,
    updateStatusMessage: String,
    isCheckingUpdate: Boolean,
    onUpdateVideoSettings: (Boolean, UpscalerMode, Boolean) -> Unit,
    onUpdateFullscreenToasts: (Boolean) -> Unit,
    onUpdateGitHubRepo: (String) -> Unit,
    onUpdateRelayUrl: (String) -> Unit,
    onCheckUpdatesNow: () -> Unit
) {
    var repoInput by rememberSaveable(settings.githubUpdateRepo) { mutableStateOf(settings.githubUpdateRepo) }
    var relayInput by rememberSaveable(settings.relayServerUrl) { mutableStateOf(settings.effectiveRelayUrl) }

    Column(
        modifier = Modifier
            .fillMaxSize()
            .verticalScroll(rememberScrollState())
            .padding(16.dp),
        verticalArrangement = Arrangement.spacedBy(14.dp)
    ) {
        Text("Video Enhancements & OTA", style = MaterialTheme.typography.headlineSmall, fontWeight = FontWeight.Bold)

        // Video GPU Enhancements Card
        Card(
            colors = CardDefaults.cardColors(containerColor = BgPanel),
            border = BorderStroke(1.dp, BorderSubtle),
            shape = RoundedCornerShape(14.dp)
        ) {
            Column(modifier = Modifier.padding(16.dp), verticalArrangement = Arrangement.spacedBy(12.dp)) {
                Text("MOBILE GPU PIPELINE (libmpv / libplacebo)", color = NvidiaGreenBright, fontSize = 11.sp, fontWeight = FontWeight.Bold)

                Row(verticalAlignment = Alignment.CenterVertically) {
                    Column(modifier = Modifier.weight(1f)) {
                        Text("60FPS Smooth Motion", color = TextPrimary, fontWeight = FontWeight.SemiBold)
                        Text("GPU temporal interpolation for 60/90/120Hz screens", color = TextSecondary, fontSize = 12.sp)
                    }
                    Switch(
                        checked = settings.smoothMotion60fps,
                        onCheckedChange = { onUpdateVideoSettings(it, settings.upscalerMode, settings.autoHdrEnabled) },
                        colors = SwitchDefaults.colors(checkedThumbColor = Color(0xFF0A0D06), checkedTrackColor = NvidiaGreen)
                    )
                }

                HorizontalDivider(color = BorderSubtle)

                Text("GPU Upscaler (GLSL Shaders)", color = TextPrimary, fontWeight = FontWeight.SemiBold)
                FlowRow(horizontalArrangement = Arrangement.spacedBy(8.dp), verticalArrangement = Arrangement.spacedBy(6.dp)) {
                    UpscalerMode.entries.forEach { mode ->
                        FilterChip(
                            selected = settings.upscalerMode == mode,
                            onClick = { onUpdateVideoSettings(settings.smoothMotion60fps, mode, settings.autoHdrEnabled) },
                            label = { Text(mode.label) },
                            colors = FilterChipDefaults.filterChipColors(
                                selectedContainerColor = Color(0xFF203308),
                                selectedLabelColor = NvidiaGreenBright
                            )
                        )
                    }
                }
                Text(settings.upscalerMode.description, color = TextSecondary, fontSize = 12.sp)

                HorizontalDivider(color = BorderSubtle)

                Row(verticalAlignment = Alignment.CenterVertically) {
                    Column(modifier = Modifier.weight(1f)) {
                        Text("Auto HDR (SDR → HDR)", color = TextPrimary, fontWeight = FontWeight.SemiBold)
                        Text("Inverse tone mapping on HDR OLED screens (skipped on native HDR)", color = TextSecondary, fontSize = 12.sp)
                    }
                    Switch(
                        checked = settings.autoHdrEnabled,
                        onCheckedChange = { onUpdateVideoSettings(settings.smoothMotion60fps, settings.upscalerMode, it) },
                        colors = SwitchDefaults.colors(checkedThumbColor = Color(0xFF0A0D06), checkedTrackColor = NvidiaGreen)
                    )
                }

                HorizontalDivider(color = BorderSubtle)

                Row(verticalAlignment = Alignment.CenterVertically) {
                    Column(modifier = Modifier.weight(1f)) {
                        Text("Fullscreen Chat Toasts", color = TextPrimary, fontWeight = FontWeight.SemiBold)
                        Text("Show incoming Watch Party messages briefly while in landscape fullscreen", color = TextSecondary, fontSize = 12.sp)
                    }
                    Switch(
                        checked = settings.fullscreenChatToasts,
                        onCheckedChange = onUpdateFullscreenToasts,
                        colors = SwitchDefaults.colors(checkedThumbColor = Color(0xFF0A0D06), checkedTrackColor = NvidiaGreen)
                    )
                }
            }
        }

        // GitHub Releases OTA Updater Card
        Card(
            colors = CardDefaults.cardColors(containerColor = BgPanel),
            border = BorderStroke(1.dp, BorderSubtle),
            shape = RoundedCornerShape(14.dp)
        ) {
            Column(modifier = Modifier.padding(16.dp), verticalArrangement = Arrangement.spacedBy(10.dp)) {
                Row(verticalAlignment = Alignment.CenterVertically) {
                    Icon(Icons.Default.SystemUpdate, contentDescription = null, tint = NvidiaGreenBright, modifier = Modifier.size(18.dp))
                    Spacer(Modifier.width(8.dp))
                    Text("OTA APP UPDATES (GITHUB RELEASES)", color = NvidiaGreenBright, fontSize = 11.sp, fontWeight = FontWeight.Bold)
                    Spacer(Modifier.weight(1f))
                    Text("v${BuildConfig.VERSION_NAME}", color = TextSecondary, fontSize = 12.sp)
                }

                OutlinedTextField(
                    value = repoInput,
                    onValueChange = { repoInput = it },
                    label = { Text("GitHub Repository (owner/repo)") },
                    placeholder = { Text("yourname/rtx-iptv-player") },
                    singleLine = true,
                    modifier = Modifier.fillMaxWidth()
                )

                Row(horizontalArrangement = Arrangement.spacedBy(8.dp)) {
                    Button(
                        enabled = !isCheckingUpdate,
                        onClick = {
                            val clean = AppUpdater.normalizeRepoSlug(repoInput)
                            repoInput = clean
                            onUpdateGitHubRepo(clean)
                            onCheckUpdatesNow()
                        },
                        colors = ButtonDefaults.buttonColors(containerColor = NvidiaGreen, contentColor = Color(0xFF0A0D06))
                    ) {
                        if (isCheckingUpdate) {
                            CircularProgressIndicator(modifier = Modifier.size(16.dp), strokeWidth = 2.dp, color = Color(0xFF0A0D06))
                            Spacer(Modifier.width(8.dp))
                        }
                        Text("Check for Updates", fontWeight = FontWeight.Bold)
                    }
                }

                if (updateStatusMessage.isNotBlank()) {
                    Text(updateStatusMessage, color = TextSecondary, fontSize = 12.sp)
                }
            }
        }

        // Internet Watch Party Relay Config Card
        Card(
            colors = CardDefaults.cardColors(containerColor = BgPanel),
            border = BorderStroke(1.dp, BorderSubtle),
            shape = RoundedCornerShape(14.dp)
        ) {
            Column(modifier = Modifier.padding(16.dp), verticalArrangement = Arrangement.spacedBy(10.dp)) {
                Text("INTERNET HOSTING RELAY (CLOUDFLARE WORKERS)", color = NvidiaGreenBright, fontSize = 11.sp, fontWeight = FontWeight.Bold)
                OutlinedTextField(
                    value = relayInput,
                    onValueChange = { relayInput = it },
                    label = { Text("Relay Worker URL") },
                    placeholder = { Text("https://rtx-iptv-relay.yourname.workers.dev") },
                    singleLine = true,
                    modifier = Modifier.fillMaxWidth()
                )
                OutlinedButton(onClick = { onUpdateRelayUrl(relayInput) }) {
                    Text("Save Relay URL")
                }
            }
        }
    }
}
