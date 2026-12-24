package com.rtxiptv.lite.party

import kotlinx.serialization.Serializable

/**
 * Exact camelCase wire-protocol mirror of Windows PC RtxIptvPlayer.Models.WatchPartyModels.cs
 */
@Serializable
data class WatchPartyMedia(
    val kind: String = "url", // "url", "youtube", "jellyfin", "local"
    val title: String = "",
    val url: String = "",
    val fallbackProxyPath: String? = null,
    val fallbackAudioProxyPath: String? = null,
    val webHlsPath: String? = null,
    val jellyfinServerUrl: String? = null,
    val jellyfinItemId: String? = null,
    val subtitlePaths: List<String> = emptyList(),
    val mediaKey: String = ""
)

@Serializable
data class PartyMemberInfo(
    val id: String = "",
    val name: String = "",
    val isHost: Boolean = false,
    val accentHex: String = "#76B900",
    val status: String = "Synced",
    val driftSeconds: Double = 0.0
) {
    val displayName: String get() = if (isHost) "$name 👑" else name

    val displayBadge: String
        get() = when {
            status == "Buffering" -> "Buffering"
            status == "Paused" -> "Paused"
            isHost -> "Host"
            kotlin.math.abs(driftSeconds) >= 0.3 -> {
                val sign = if (driftSeconds >= 0) "+" else ""
                "${sign}${"%.1f".format(driftSeconds)}s"
            }
            else -> "Synced"
        }
}

data class ChatMessageItem(
    val timestamp: String,
    val sender: String,
    val text: String,
    val accentHex: String = "#9AA4B2",
    val isSystem: Boolean = false
)

@Serializable
data class PartyWireMessage(
    val type: String = "",
    val seq: Long = 0,
    val serverTimeMs: Long = 0,
    val clientTimeMs: Long = 0,
    val memberId: String? = null,
    val sender: String? = null,
    val accentHex: String? = null,
    val text: String? = null,
    val action: String? = null,
    val isPaused: Boolean = false,
    val positionSec: Double = 0.0,
    val status: String? = null,
    val driftSeconds: Double = 0.0,
    val allowAnyoneControl: Boolean = false,
    val roomCode: String? = null,
    val media: WatchPartyMedia? = null,
    val members: List<PartyMemberInfo>? = null
)

data class ParsedPartyInvite(
    val baseHttpUrl: String,
    val roomCode: String
)

sealed class SyncCorrection {
    data object None : SyncCorrection()
    data class AdjustSpeed(val speed: Double) : SyncCorrection()
    data class HardSeek(val targetSec: Double) : SyncCorrection()
}
