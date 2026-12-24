package com.rtxiptv.lite.data

import android.content.Context
import android.os.Build
import androidx.datastore.preferences.core.booleanPreferencesKey
import androidx.datastore.preferences.core.edit
import androidx.datastore.preferences.core.stringPreferencesKey
import androidx.datastore.preferences.preferencesDataStore
import com.rtxiptv.lite.BuildConfig
import kotlinx.coroutines.flow.Flow
import kotlinx.coroutines.flow.map
import java.util.UUID

private val Context.dataStore by preferencesDataStore(name = "rtx_iptv_lite_prefs")

enum class UpscalerMode(val label: String, val shortLabel: String, val description: String) {
    OFF("Off (Standard)", "Native", "Default GPU Lanczos scaling"),
    CAS("CAS Sharpen", "CAS", "Crisp detail, low battery & heat (Recommended)"),
    FSRCNNX("FSRCNNX 2× (AI)", "FSRCNNX", "Neural 2× super-resolution for 720p/1080p"),
    ARTCNN("ArtCNN 2× (Sharp)", "ArtCNN", "Sharp neural upscaler for anime & clean video");

    companion object {
        fun fromName(name: String?): UpscalerMode =
            entries.firstOrNull { it.name.equals(name, ignoreCase = true) } ?: CAS
    }
}

data class UserSettings(
    val nickname: String = Build.MODEL?.take(18)?.ifBlank { "Android" } ?: "Android",
    val smoothMotion60fps: Boolean = true,
    val upscalerMode: UpscalerMode = UpscalerMode.CAS,
    val autoHdrEnabled: Boolean = false,
    val fullscreenChatToasts: Boolean = true,
    val lastPartyLink: String = "",
    val recentPartyLinks: List<String> = emptyList(),
    val jellyfinServerUrl: String = "",
    val jellyfinServerName: String = "",
    val jellyfinUserId: String = "",
    val jellyfinUsername: String = "",
    val jellyfinAccessToken: String = "",
    val jellyfinDeviceId: String = "",
    val savedM3uUrl: String = "",
    val githubUpdateRepo: String = BuildConfig.DEFAULT_GITHUB_REPO,
    val relayServerUrl: String = BuildConfig.DEFAULT_RELAY_URL,
    val hostRoomPassword: String = "",
    val hostAllowAnyoneControl: Boolean = false,
    val hostAllowGuestStream: Boolean = true
) {
    val isJellyfinSignedIn: Boolean
        get() = jellyfinServerUrl.isNotBlank() &&
            jellyfinUserId.isNotBlank() &&
            jellyfinAccessToken.isNotBlank()

    val effectiveUpdateRepo: String
        get() = githubUpdateRepo.ifBlank { BuildConfig.DEFAULT_GITHUB_REPO }

    val effectiveRelayUrl: String
        get() = relayServerUrl.ifBlank { BuildConfig.DEFAULT_RELAY_URL }.trimEnd('/')
}

class AppPreferences(private val context: Context) {
    private object Keys {
        val NICKNAME = stringPreferencesKey("nickname")
        val SMOOTH_60FPS = booleanPreferencesKey("smooth_60fps")
        val UPSCALER = stringPreferencesKey("upscaler_mode")
        val AUTO_HDR = booleanPreferencesKey("auto_hdr")
        val FS_TOASTS = booleanPreferencesKey("fullscreen_chat_toasts")
        val LAST_PARTY_LINK = stringPreferencesKey("last_party_link")
        val RECENT_PARTY_LINKS = stringPreferencesKey("recent_party_links")
        val JF_SERVER_URL = stringPreferencesKey("jf_server_url")
        val JF_SERVER_NAME = stringPreferencesKey("jf_server_name")
        val JF_USER_ID = stringPreferencesKey("jf_user_id")
        val JF_USERNAME = stringPreferencesKey("jf_username")
        val JF_TOKEN = stringPreferencesKey("jf_token")
        val JF_DEVICE_ID = stringPreferencesKey("jf_device_id")
        val SAVED_M3U_URL = stringPreferencesKey("saved_m3u_url")
        val GITHUB_REPO = stringPreferencesKey("github_update_repo")
        val RELAY_URL = stringPreferencesKey("relay_server_url")
        val HOST_PW = stringPreferencesKey("host_room_password")
        val HOST_ANYONE = booleanPreferencesKey("host_allow_anyone")
        val HOST_GUEST_STREAM = booleanPreferencesKey("host_allow_guest_stream")
    }

    val settingsFlow: Flow<UserSettings> = context.dataStore.data.map { p ->
        val defaultNick = Build.MODEL?.take(18)?.ifBlank { "Android" } ?: "Android"
        val recents = p[Keys.RECENT_PARTY_LINKS]
            ?.split("\n")
            ?.map { it.trim() }
            ?.filter { it.isNotEmpty() }
            ?: emptyList()

        UserSettings(
            nickname = p[Keys.NICKNAME]?.ifBlank { defaultNick } ?: defaultNick,
            smoothMotion60fps = p[Keys.SMOOTH_60FPS] ?: true,
            upscalerMode = UpscalerMode.fromName(p[Keys.UPSCALER]),
            autoHdrEnabled = p[Keys.AUTO_HDR] ?: false,
            fullscreenChatToasts = p[Keys.FS_TOASTS] ?: true,
            lastPartyLink = p[Keys.LAST_PARTY_LINK] ?: "",
            recentPartyLinks = recents,
            jellyfinServerUrl = p[Keys.JF_SERVER_URL] ?: "",
            jellyfinServerName = p[Keys.JF_SERVER_NAME] ?: "",
            jellyfinUserId = p[Keys.JF_USER_ID] ?: "",
            jellyfinUsername = p[Keys.JF_USERNAME] ?: "",
            jellyfinAccessToken = p[Keys.JF_TOKEN] ?: "",
            jellyfinDeviceId = p[Keys.JF_DEVICE_ID] ?: "",
            savedM3uUrl = p[Keys.SAVED_M3U_URL] ?: "",
            githubUpdateRepo = p[Keys.GITHUB_REPO] ?: BuildConfig.DEFAULT_GITHUB_REPO,
            relayServerUrl = p[Keys.RELAY_URL] ?: BuildConfig.DEFAULT_RELAY_URL,
            hostRoomPassword = p[Keys.HOST_PW] ?: "",
            hostAllowAnyoneControl = p[Keys.HOST_ANYONE] ?: false,
            hostAllowGuestStream = p[Keys.HOST_GUEST_STREAM] ?: true
        )
    }

    suspend fun ensureDeviceId(): String {
        var existing = ""
        context.dataStore.edit { p ->
            existing = p[Keys.JF_DEVICE_ID] ?: ""
            if (existing.isBlank()) {
                existing = UUID.randomUUID().toString().replace("-", "")
                p[Keys.JF_DEVICE_ID] = existing
            }
        }
        return existing
    }

    suspend fun updateNickname(nick: String) {
        context.dataStore.edit { it[Keys.NICKNAME] = nick.trim().take(24) }
    }

    suspend fun updateVideoSettings(smooth60: Boolean, upscaler: UpscalerMode, autoHdr: Boolean) {
        context.dataStore.edit {
            it[Keys.SMOOTH_60FPS] = smooth60
            it[Keys.UPSCALER] = upscaler.name
            it[Keys.AUTO_HDR] = autoHdr
        }
    }

    suspend fun updateFullscreenToasts(enabled: Boolean) {
        context.dataStore.edit { it[Keys.FS_TOASTS] = enabled }
    }

    suspend fun recordPartyLink(link: String) {
        val clean = link.trim()
        if (clean.isBlank()) return
        context.dataStore.edit { p ->
            p[Keys.LAST_PARTY_LINK] = clean
            val current = (p[Keys.RECENT_PARTY_LINKS] ?: "")
                .split("\n")
                .map { it.trim() }
                .filter { it.isNotEmpty() && !it.equals(clean, ignoreCase = true) }
            val updated = (listOf(clean) + current).take(6)
            p[Keys.RECENT_PARTY_LINKS] = updated.joinToString("\n")
        }
    }

    suspend fun saveJellyfinSession(
        serverUrl: String,
        serverName: String,
        userId: String,
        username: String,
        accessToken: String,
        deviceId: String
    ) {
        context.dataStore.edit { p ->
            p[Keys.JF_SERVER_URL] = serverUrl
            p[Keys.JF_SERVER_NAME] = serverName
            p[Keys.JF_USER_ID] = userId
            p[Keys.JF_USERNAME] = username
            p[Keys.JF_TOKEN] = accessToken
            p[Keys.JF_DEVICE_ID] = deviceId
        }
    }

    suspend fun clearJellyfinSession() {
        context.dataStore.edit { p ->
            p.remove(Keys.JF_USER_ID)
            p.remove(Keys.JF_TOKEN)
            p.remove(Keys.JF_SERVER_NAME)
        }
    }

    suspend fun saveM3uUrl(url: String) {
        context.dataStore.edit { it[Keys.SAVED_M3U_URL] = url.trim() }
    }

    suspend fun updateGitHubRepo(repoSlug: String) {
        context.dataStore.edit { it[Keys.GITHUB_REPO] = repoSlug.trim() }
    }

    suspend fun updateRelayUrl(url: String) {
        context.dataStore.edit { it[Keys.RELAY_URL] = url.trim().trimEnd('/') }
    }

    suspend fun updateHostOptions(password: String, allowAnyone: Boolean, allowGuestStream: Boolean) {
        context.dataStore.edit {
            it[Keys.HOST_PW] = password.trim()
            it[Keys.HOST_ANYONE] = allowAnyone
            it[Keys.HOST_GUEST_STREAM] = allowGuestStream
        }
    }
}
