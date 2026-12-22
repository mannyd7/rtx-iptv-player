package com.rtxiptv.lite.updater

import android.content.Context
import android.content.Intent
import androidx.core.content.FileProvider
import com.rtxiptv.lite.BuildConfig
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.withContext
import kotlinx.serialization.json.Json
import kotlinx.serialization.json.contentOrNull
import kotlinx.serialization.json.jsonArray
import kotlinx.serialization.json.jsonObject
import kotlinx.serialization.json.jsonPrimitive
import kotlinx.serialization.json.longOrNull
import okhttp3.OkHttpClient
import okhttp3.Request
import java.io.File
import java.util.concurrent.TimeUnit

data class AndroidUpdateInfo(
    val currentVersion: String,
    val latestVersion: String,
    val tagName: String,
    val releaseNotes: String,
    val releasePageUrl: String,
    val apkDownloadUrl: String?,
    val apkFileName: String?,
    val apkSizeBytes: Long,
    val isUpdateAvailable: Boolean
)

/**
 * Serverless OTA updater backed by public GitHub Releases:
 * Checks GET https://api.github.com/repos/{owner}/{repo}/releases/latest
 * and downloads + launches Android's native Package Installer via FileProvider.
 */
object AppUpdater {
    private val json = Json { ignoreUnknownKeys = true }
    private val http = OkHttpClient.Builder()
        .connectTimeout(15, TimeUnit.SECONDS)
        .readTimeout(120, TimeUnit.SECONDS)
        .build()

    fun normalizeRepoSlug(raw: String?): String {
        if (raw.isNullOrBlank()) return ""
        var s = raw.trim()
        s = s.removePrefix("https://github.com/")
            .removePrefix("http://github.com/")
            .removePrefix("github.com/")
            .trim('/')
            .removeSuffix(".git")
        val parts = s.split('/').filter { it.isNotBlank() }
        return if (parts.size >= 2) "${parts[0]}/${parts[1]}" else ""
    }

    fun compareVersions(latest: String, current: String): Int {
        fun parse(v: String): List<Int> {
            val clean = v.trim().trimStart('v', 'V').substringBefore('-').substringBefore('+')
            return clean.split('.').map { it.toIntOrNull() ?: 0 }
        }
        val a = parse(latest)
        val b = parse(current)
        val maxLen = maxOf(a.size, b.size)
        for (i in 0 until maxLen) {
            val va = a.getOrElse(i) { 0 }
            val vb = b.getOrElse(i) { 0 }
            if (va != vb) return va.compareTo(vb)
        }
        return 0
    }

    suspend fun checkForUpdate(repoSlug: String): AndroidUpdateInfo = withContext(Dispatchers.IO) {
        val normalized = normalizeRepoSlug(repoSlug)
        require(normalized.isNotBlank()) { "Set a GitHub repository (owner/repo) first." }

        val req = Request.Builder()
            .url("https://api.github.com/repos/$normalized/releases/latest")
            .header("User-Agent", "RtxIptvLite-Android/${BuildConfig.VERSION_NAME}")
            .header("Accept", "application/vnd.github+json")
            .get()
            .build()

        http.newCall(req).execute().use { resp ->
            if (resp.code == 404) error("No public releases found at github.com/$normalized")
            if (!resp.isSuccessful) error("GitHub HTTP ${resp.code}")

            val body = resp.body?.string().orEmpty()
            val root = json.parseToJsonElement(body).jsonObject
            val tag = root["tag_name"]?.jsonPrimitive?.contentOrNull.orEmpty()
            val latestVer = tag.trimStart('v', 'V')
            val notes = root["body"]?.jsonPrimitive?.contentOrNull.orEmpty()
            val htmlUrl = root["html_url"]?.jsonPrimitive?.contentOrNull
                ?: "https://github.com/$normalized/releases"

            var apkUrl: String? = null
            var apkName: String? = null
            var apkSize = 0L

            val assets = root["assets"]?.jsonArray
            if (assets != null) {
                for (el in assets) {
                    val o = el.jsonObject
                    val name = o["name"]?.jsonPrimitive?.contentOrNull.orEmpty()
                    if (name.endsWith(".apk", ignoreCase = true)) {
                        apkName = name
                        apkUrl = o["browser_download_url"]?.jsonPrimitive?.contentOrNull
                        apkSize = o["size"]?.jsonPrimitive?.longOrNull ?: 0L
                        if (name.contains("RtxIptvLite", ignoreCase = true)) break
                    }
                }
            }

            val current = BuildConfig.VERSION_NAME.substringBefore('-')
            val isNewer = latestVer.isNotBlank() && compareVersions(latestVer, current) > 0

            AndroidUpdateInfo(
                currentVersion = current,
                latestVersion = latestVer.ifBlank { current },
                tagName = tag,
                releaseNotes = notes,
                releasePageUrl = htmlUrl,
                apkDownloadUrl = apkUrl,
                apkFileName = apkName,
                apkSizeBytes = apkSize,
                isUpdateAvailable = isNewer
            )
        }
    }

    suspend fun downloadApk(
        context: Context,
        info: AndroidUpdateInfo,
        onProgress: (Float) -> Unit
    ): File = withContext(Dispatchers.IO) {
        val url = info.apkDownloadUrl ?: error("Release has no .apk asset.")
        val dir = File(context.cacheDir, "updates").apply { mkdirs() }
        // Clean old APKs first
        dir.listFiles()?.forEach { it.delete() }
        val target = File(dir, info.apkFileName ?: "RtxIptvLite-update.apk")

        val req = Request.Builder()
            .url(url)
            .header("User-Agent", "RtxIptvLite-Android/${BuildConfig.VERSION_NAME}")
            .get()
            .build()

        http.newCall(req).execute().use { resp ->
            if (!resp.isSuccessful) error("Download failed (HTTP ${resp.code})")
            val total = (resp.body?.contentLength() ?: -1L).takeIf { it > 0 } ?: info.apkSizeBytes
            val input = resp.body?.byteStream() ?: error("Empty download body")
            target.outputStream().use { out ->
                val buf = ByteArray(32768)
                var written = 0L
                while (true) {
                    val read = input.read(buf)
                    if (read <= 0) break
                    out.write(buf, 0, read)
                    written += read
                    if (total > 0) {
                        onProgress((written.toFloat() / total.toFloat()).coerceIn(0f, 1f))
                    }
                }
            }
        }
        onProgress(1f)
        target
    }

    fun launchApkInstaller(context: Context, apkFile: File) {
        val uri = FileProvider.getUriForFile(
            context,
            "${context.packageName}.fileprovider",
            apkFile
        )
        val intent = Intent(Intent.ACTION_VIEW).apply {
            setDataAndType(uri, "application/vnd.android.package-archive")
            addFlags(Intent.FLAG_GRANT_READ_URI_PERMISSION)
            addFlags(Intent.FLAG_ACTIVITY_NEW_TASK)
        }
        context.startActivity(intent)
    }
}
