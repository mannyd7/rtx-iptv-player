package com.rtxiptv.lite.jellyfin

import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.withContext
import kotlinx.serialization.json.Json
import kotlinx.serialization.json.JsonArray
import kotlinx.serialization.json.JsonElement
import kotlinx.serialization.json.JsonObject
import kotlinx.serialization.json.booleanOrNull
import kotlinx.serialization.json.contentOrNull
import kotlinx.serialization.json.intOrNull
import kotlinx.serialization.json.jsonArray
import kotlinx.serialization.json.jsonObject
import kotlinx.serialization.json.jsonPrimitive
import kotlinx.serialization.json.longOrNull
import okhttp3.MediaType.Companion.toMediaType
import okhttp3.OkHttpClient
import okhttp3.Request
import okhttp3.RequestBody.Companion.toRequestBody
import java.net.URLEncoder
import java.util.concurrent.TimeUnit

data class JellyfinPublicInfo(
    val baseUrl: String,
    val serverName: String,
    val version: String,
    val quickConnectEnabled: Boolean
)

data class JellyfinAuthResult(
    val userId: String,
    val username: String,
    val accessToken: String
)

data class JellyfinQuickConnectState(
    val code: String,
    val secret: String,
    val authenticated: Boolean
)

data class JellyfinLibrary(
    val id: String,
    val name: String,
    val isSpecialView: Boolean = false
)

data class JellyfinItem(
    val id: String,
    val name: String,
    val type: String,
    val seriesName: String? = null,
    val year: Int? = null,
    val seasonNumber: Int? = null,
    val episodeNumber: Int? = null,
    val runTimeTicks: Long = 0,
    val playbackPositionTicks: Long = 0,
    val posterUrl: String? = null
) {
    val isPlayable: Boolean get() = type in setOf("Movie", "Episode", "Video", "TvChannel", "MusicVideo")
    val isContainer: Boolean get() = type in setOf("Series", "Season", "Folder", "BoxSet")

    val displayTitle: String
        get() = if (type == "Episode" && seasonNumber != null && episodeNumber != null) {
            val code = "S%02dE%02d".format(seasonNumber, episodeNumber)
            if (!seriesName.isNullOrBlank()) "$seriesName — $code" else "$code • $name"
        } else name

    val subtitle: String
        get() = buildList {
            if (type == "Episode" && !seriesName.isNullOrBlank()) add(name)
            else if (type == "Series") add("Series")
            else if (type == "Season") add("Season")
            year?.let { if (type == "Movie" || type == "Series") add(it.toString()) }
            if (runTimeTicks > 0) {
                val mins = (runTimeTicks / 600_000_000L).toInt()
                if (mins > 0) add("${mins}m")
            }
        }.joinToString(" • ")

    val resumeSeconds: Double
        get() = if (playbackPositionTicks > 0) playbackPositionTicks / 10_000_000.0 else 0.0
}

data class JellyfinPlaybackInfo(
    val serverUrl: String,
    val itemId: String,
    val directPlayUrl: String,
    val safariHlsUrl: String,
    val subtitleUrls: List<String>,
    val title: String,
    val resumeSeconds: Double
)

class JellyfinApiClient {
    private val json = Json { ignoreUnknownKeys = true }
    private val http = OkHttpClient.Builder()
        .connectTimeout(12, TimeUnit.SECONDS)
        .readTimeout(20, TimeUnit.SECONDS)
        .build()
    private val jsonMedia = "application/json; charset=utf-8".toMediaType()

    companion object {
        fun normalizeServerUrl(raw: String): String {
            var s = raw.trim()
            if (s.isBlank()) return ""
            if (!s.startsWith("http://", ignoreCase = true) &&
                !s.startsWith("https://", ignoreCase = true)
            ) {
                s = "https://$s"
            }
            s = s.substringBefore('#').substringBefore('?').trimEnd('/')
            if (s.endsWith("/web", ignoreCase = true)) {
                s = s.dropLast(4).trimEnd('/')
            }
            return s
        }
    }

    private fun authHeader(deviceId: String, token: String? = null): String {
        val base = "MediaBrowser Client=\"RTX IPTV Lite\", Device=\"Android\", DeviceId=\"$deviceId\", Version=\"1.0.0\""
        return if (!token.isNullOrBlank()) "$base, Token=\"$token\"" else base
    }

    suspend fun getPublicInfo(rawUrl: String): JellyfinPublicInfo = withContext(Dispatchers.IO) {
        val base = normalizeServerUrl(rawUrl)
        require(base.isNotBlank()) { "Enter your Jellyfin server URL" }

        val infoObj = getJsonObject("$base/System/Info/Public", deviceId = "probe", token = null)
        val serverName = infoObj.str("ServerName") ?: "Jellyfin Server"
        val version = infoObj.str("Version") ?: ""

        val qcEnabled = runCatching {
            val req = Request.Builder()
                .url("$base/QuickConnect/Enabled")
                .header("Authorization", authHeader("probe"))
                .header("Accept", "application/json")
                .get()
                .build()
            http.newCall(req).execute().use { resp ->
                resp.isSuccessful && (resp.body?.string()?.trim()?.equals("true", ignoreCase = true) == true)
            }
        }.getOrDefault(false)

        JellyfinPublicInfo(base, serverName, version, qcEnabled)
    }

    suspend fun authenticateByName(
        baseUrl: String,
        username: String,
        password: String,
        deviceId: String
    ): JellyfinAuthResult = withContext(Dispatchers.IO) {
        val base = normalizeServerUrl(baseUrl)
        val bodyJson = """{"Username":${escapeJson(username)},"Pw":${escapeJson(password)}}"""
        val req = Request.Builder()
            .url("$base/Users/AuthenticateByName")
            .header("Authorization", authHeader(deviceId))
            .header("Accept", "application/json")
            .post(bodyJson.toRequestBody(jsonMedia))
            .build()

        val obj = executeJsonObject(req)
        val token = obj.str("AccessToken") ?: error("Missing access token")
        val user = obj["User"]?.jsonObject ?: error("Missing user object")
        val userId = user.str("Id") ?: error("Missing user ID")
        val name = user.str("Name") ?: username
        JellyfinAuthResult(userId, name, token)
    }

    suspend fun initiateQuickConnect(baseUrl: String, deviceId: String): JellyfinQuickConnectState =
        withContext(Dispatchers.IO) {
            val base = normalizeServerUrl(baseUrl)
            val emptyBody = ByteArray(0).toRequestBody(null)
            val postReq = Request.Builder()
                .url("$base/QuickConnect/Initiate")
                .header("Authorization", authHeader(deviceId))
                .header("Accept", "application/json")
                .post(emptyBody)
                .build()

            val obj = http.newCall(postReq).execute().use { resp ->
                if (resp.code == 405) {
                    // Fallback for older Jellyfin servers that used GET /QuickConnect/Initiate
                    val getReq = Request.Builder()
                        .url("$base/QuickConnect/Initiate")
                        .header("Authorization", authHeader(deviceId))
                        .header("Accept", "application/json")
                        .get()
                        .build()
                    executeJsonObject(getReq)
                } else {
                    val body = resp.body?.string().orEmpty()
                    if (!resp.isSuccessful) {
                        error("Jellyfin HTTP ${resp.code}: ${body.take(120)}")
                    }
                    json.parseToJsonElement(body).jsonObject
                }
            }

            JellyfinQuickConnectState(
                code = obj.str("Code") ?: error("Missing Quick Connect code"),
                secret = obj.str("Secret") ?: error("Missing Quick Connect secret"),
                authenticated = obj.bool("Authenticated") ?: false
            )
        }

    suspend fun pollQuickConnect(
        baseUrl: String,
        secret: String,
        deviceId: String
    ): JellyfinAuthResult? = withContext(Dispatchers.IO) {
        val base = normalizeServerUrl(baseUrl)
        val encSecret = URLEncoder.encode(secret, "UTF-8")
        val checkReq = Request.Builder()
            .url("$base/QuickConnect/Connect?secret=$encSecret")
            .header("Authorization", authHeader(deviceId))
            .header("Accept", "application/json")
            .get()
            .build()

        val authenticated = runCatching {
            http.newCall(checkReq).execute().use { resp ->
                if (!resp.isSuccessful) return@use false
                val body = resp.body?.string().orEmpty()
                json.parseToJsonElement(body).jsonObject.bool("Authenticated") == true
            }
        }.getOrDefault(false)

        if (!authenticated) return@withContext null

        val bodyJson = """{"Secret":${escapeJson(secret)}}"""
        val req = Request.Builder()
            .url("$base/Users/AuthenticateWithQuickConnect")
            .header("Authorization", authHeader(deviceId))
            .header("Accept", "application/json")
            .post(bodyJson.toRequestBody(jsonMedia))
            .build()
        val obj = executeJsonObject(req)
        val token = obj.str("AccessToken") ?: return@withContext null
        val user = obj["User"]?.jsonObject ?: return@withContext null
        JellyfinAuthResult(
            userId = user.str("Id") ?: return@withContext null,
            username = user.str("Name") ?: "User",
            accessToken = token
        )
    }

    suspend fun getLibraries(
        baseUrl: String,
        userId: String,
        token: String,
        deviceId: String
    ): List<JellyfinLibrary> = withContext(Dispatchers.IO) {
        val base = normalizeServerUrl(baseUrl)
        val obj = getJsonObject("$base/Users/$userId/Views", deviceId, token)
        val items = obj["Items"]?.jsonArray ?: JsonArray(emptyList())
        val libs = mutableListOf(
            JellyfinLibrary("__resume__", "Continue Watching", isSpecialView = true)
        )
        for (el in items) {
            val o = el.jsonObject
            val id = o.str("Id") ?: continue
            val name = o.str("Name") ?: continue
            libs.add(JellyfinLibrary(id, name))
        }
        libs
    }

    suspend fun getLibraryItems(
        baseUrl: String,
        userId: String,
        token: String,
        deviceId: String,
        parentId: String,
        searchTerm: String? = null
    ): List<JellyfinItem> = withContext(Dispatchers.IO) {
        val base = normalizeServerUrl(baseUrl)
        val url = when {
            !searchTerm.isNullOrBlank() -> {
                val q = URLEncoder.encode(searchTerm.trim(), "UTF-8")
                "$base/Users/$userId/Items?SearchTerm=$q&Recursive=true&IncludeItemTypes=Movie,Series,Episode,Video&Limit=60&Fields=PrimaryImageAspectRatio"
            }
            parentId == "__resume__" -> {
                "$base/Users/$userId/Items/Resume?Limit=40&MediaTypes=Video"
            }
            else -> {
                "$base/Users/$userId/Items?ParentId=$parentId&SortBy=SortName&SortOrder=Ascending&Limit=100"
            }
        }
        val obj = getJsonObject(url, deviceId, token)
        val arr = obj["Items"]?.jsonArray ?: JsonArray(emptyList())
        arr.mapNotNull { parseItem(base, token, it) }
    }

    suspend fun resolveDirectPlay(
        baseUrl: String,
        userId: String,
        token: String,
        deviceId: String,
        itemId: String,
        fallbackTitle: String = "Jellyfin Video"
    ): JellyfinPlaybackInfo = withContext(Dispatchers.IO) {
        val base = normalizeServerUrl(baseUrl)
        val obj = getJsonObject("$base/Users/$userId/Items/$itemId", deviceId, token)
        val item = parseItem(base, token, obj)
        val mediaSources = obj["MediaSources"]?.jsonArray
        val firstSource = mediaSources?.firstOrNull()?.jsonObject
        val mediaSourceId = firstSource?.str("Id") ?: itemId

        val directUrl = "$base/Videos/$itemId/stream?static=true&mediaSourceId=$mediaSourceId&api_key=$token"
        val safariHlsUrl = "$base/Videos/$itemId/main.m3u8?mediaSourceId=$mediaSourceId&VideoCodec=h264&AudioCodec=aac&MaxAudioChannels=2&TranscodingMaxAudioChannels=2&SegmentContainer=ts&api_key=$token"

        val subs = mutableListOf<String>()
        val streams = firstSource?.get("MediaStreams")?.jsonArray
        if (streams != null) {
            for (s in streams) {
                val so = s.jsonObject
                if (so.str("Type").equals("Subtitle", ignoreCase = true) &&
                    so.bool("IsExternal") == true
                ) {
                    val idx = so.int("Index") ?: continue
                    val codec = so.str("Codec")?.lowercase() ?: "srt"
                    subs.add("$base/Videos/$itemId/$mediaSourceId/Subtitles/$idx/Stream.$codec?api_key=$token")
                }
            }
        }

        JellyfinPlaybackInfo(
            serverUrl = base,
            itemId = itemId,
            directPlayUrl = directUrl,
            safariHlsUrl = safariHlsUrl,
            subtitleUrls = subs,
            title = item?.displayTitle ?: fallbackTitle,
            resumeSeconds = item?.resumeSeconds ?: 0.0
        )
    }

    private fun parseItem(base: String, token: String, el: JsonElement): JellyfinItem? {
        val o = el.jsonObject
        val id = o.str("Id") ?: return null
        val name = o.str("Name") ?: return null
        val type = o.str("Type") ?: ""
        val userData = o["UserData"]?.jsonObject
        val imageTags = o["ImageTags"]?.jsonObject
        val primaryTag = imageTags?.str("Primary")
        val posterUrl = if (!primaryTag.isNullOrBlank()) {
            "$base/Items/$id/Images/Primary?fillWidth=320&quality=85&tag=$primaryTag&api_key=$token"
        } else null

        return JellyfinItem(
            id = id,
            name = name,
            type = type,
            seriesName = o.str("SeriesName"),
            year = o.int("ProductionYear"),
            seasonNumber = o.int("ParentIndexNumber"),
            episodeNumber = o.int("IndexNumber"),
            runTimeTicks = o.long("RunTimeTicks") ?: 0L,
            playbackPositionTicks = userData?.long("PlaybackPositionTicks") ?: 0L,
            posterUrl = posterUrl
        )
    }

    private fun getJsonObject(url: String, deviceId: String, token: String?): JsonObject {
        val req = Request.Builder()
            .url(url)
            .header("Authorization", authHeader(deviceId, token))
            .header("Accept", "application/json")
            .get()
            .build()
        return executeJsonObject(req)
    }

    private fun executeJsonObject(req: Request): JsonObject {
        http.newCall(req).execute().use { resp ->
            val body = resp.body?.string().orEmpty()
            if (!resp.isSuccessful) {
                error("Jellyfin HTTP ${resp.code}: ${body.take(120)}")
            }
            return json.parseToJsonElement(body).jsonObject
        }
    }

    private fun JsonObject.str(key: String): String? = this[key]?.jsonPrimitive?.contentOrNull
    private fun JsonObject.bool(key: String): Boolean? = this[key]?.jsonPrimitive?.booleanOrNull
    private fun JsonObject.int(key: String): Int? = this[key]?.jsonPrimitive?.intOrNull
    private fun JsonObject.long(key: String): Long? = this[key]?.jsonPrimitive?.longOrNull

    private fun escapeJson(s: String): String =
        "\"" + s.replace("\\", "\\\\").replace("\"", "\\\"") + "\""
}
