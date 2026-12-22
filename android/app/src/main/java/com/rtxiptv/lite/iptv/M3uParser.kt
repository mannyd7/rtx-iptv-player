package com.rtxiptv.lite.iptv

import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.withContext
import okhttp3.OkHttpClient
import okhttp3.Request
import java.util.concurrent.TimeUnit

data class IptvChannel(
    val name: String,
    val group: String,
    val url: String
)

object M3uParser {
    private val http = OkHttpClient.Builder()
        .connectTimeout(12, TimeUnit.SECONDS)
        .readTimeout(20, TimeUnit.SECONDS)
        .build()

    suspend fun fetchAndParse(m3uUrl: String): List<IptvChannel> = withContext(Dispatchers.IO) {
        val req = Request.Builder()
            .url(m3uUrl.trim())
            .header("User-Agent", "VLC/3.0.21 LibVLC/3.0.21")
            .get()
            .build()
        http.newCall(req).execute().use { resp ->
            if (!resp.isSuccessful) error("HTTP ${resp.code}")
            val content = resp.body?.string().orEmpty()
            parse(content)
        }
    }

    fun parse(content: String): List<IptvChannel> {
        val result = mutableListOf<IptvChannel>()
        var pendingName: String? = null
        var pendingGroup = "General"

        for (rawLine in content.lineSequence()) {
            val line = rawLine.trim()
            if (line.isEmpty()) continue
            if (line.startsWith("#EXTINF:", ignoreCase = true)) {
                pendingName = line.substringAfterLast(',', "").trim().ifBlank { "Channel" }
                val groupMatch = Regex("""group-title="([^"]*)"""").find(line)
                pendingGroup = groupMatch?.groupValues?.getOrNull(1)?.ifBlank { "General" } ?: "General"
            } else if (!line.startsWith("#")) {
                result.add(
                    IptvChannel(
                        name = pendingName ?: line.substringAfterLast('/').ifBlank { "Stream" },
                        group = pendingGroup,
                        url = line
                    )
                )
                pendingName = null
                pendingGroup = "General"
            }
        }
        return result
    }
}
