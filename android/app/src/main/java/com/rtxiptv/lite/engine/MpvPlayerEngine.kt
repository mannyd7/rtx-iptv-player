package com.rtxiptv.lite.engine

import android.content.Context
import android.view.Surface
import com.rtxiptv.lite.data.UpscalerMode
import dev.jdtech.mpv.MPVLib
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.flow.asStateFlow

data class MediaTrack(
    val id: Int,
    val title: String,
    val language: String,
    val codec: String,
    val selected: Boolean
) {
    val label: String
        get() = buildList {
            if (title.isNotBlank()) add(title)
            if (language.isNotBlank()) add(language.uppercase())
            if (codec.isNotBlank()) add(codec.uppercase())
        }.joinToString(" • ").ifBlank { "Track $id" }
}

data class PlayerUiState(
    val isInitialized: Boolean = false,
    val title: String = "",
    val positionSec: Double = 0.0,
    val durationSec: Double = 0.0,
    val isPaused: Boolean = false,
    val isBuffering: Boolean = false,
    val isSeekable: Boolean = false,
    val speed: Double = 1.0,
    val videoWidth: Int = 0,
    val videoHeight: Int = 0,
    val containerFps: Double = 0.0,
    val estimatedOutputFps: Double = 0.0,
    val isSourceHdr: Boolean = false,
    val smoothMotion60fps: Boolean = true,
    val upscalerMode: UpscalerMode = UpscalerMode.CAS,
    val autoHdrEnabled: Boolean = false,
    val audioTracks: List<MediaTrack> = emptyList(),
    val subtitleTracks: List<MediaTrack> = emptyList(),
    val errorText: String? = null
) {
    val wantsHdrWindow: Boolean get() = isSourceHdr || autoHdrEnabled

    val telemetryBadge: String
        get() = buildList {
            if (videoHeight > 0) add("${videoHeight}p")
            val fps = if (estimatedOutputFps > 1.0) estimatedOutputFps else containerFps
            if (smoothMotion60fps) add("60fps Smooth")
            else if (fps > 1.0) add("${"%.0f".format(fps)}fps")
            if (upscalerMode != UpscalerMode.OFF) add(upscalerMode.shortLabel)
            if (isSourceHdr) add("HDR")
            else if (autoHdrEnabled) add("Auto-HDR")
        }.joinToString(" · ").ifBlank { "Ready" }
}

/**
 * Embedded libmpv engine configured with vo=gpu-next (libplacebo) for Android:
 * - 60FPS Smooth Motion: video-sync=display-resample + interpolation=yes + tscale=oversample
 * - GPU GLSL Upscaling: CAS Sharpen, FSRCNNX 2x, ArtCNN 2x
 * - Auto HDR: inverse-tone-mapping=yes + target-colorspace-hint=yes (auto-skipped for native HDR)
 */
class MpvPlayerEngine(private val context: Context) {
    private val _state = MutableStateFlow(PlayerUiState())
    val state: StateFlow<PlayerUiState> = _state.asStateFlow()

    @Volatile
    private var mpv: MPVLib? = null

    @Volatile
    private var surfaceAttached = false

    private var pendingUrl: String? = null
    private var pendingAudioUrl: String? = null
    private var pendingSubUrls: List<String> = emptyList()
    private var pendingStartSec: Double = 0.0
    private var pendingTitle: String = ""

    private val observer = object : MPVLib.EventObserver {
        override fun event(eventId: Int) {
            when (eventId) {
                MPVLib.MpvEvent.MPV_EVENT_FILE_LOADED -> {
                    refreshTracks()
                    applyAutoHdrInternal()
                    val m = mpv ?: return
                    for (sub in pendingSubUrls) {
                        runCatching { m.command(arrayOf("sub-add", sub, "auto")) }
                    }
                    pendingSubUrls = emptyList()
                }
                MPVLib.MpvEvent.MPV_EVENT_VIDEO_RECONFIG -> {
                    refreshVideoInfo()
                    applyAutoHdrInternal()
                }
                MPVLib.MpvEvent.MPV_EVENT_END_FILE -> {
                    _state.value = _state.value.copy(isBuffering = false)
                }
            }
        }

        override fun eventProperty(property: String) {
            // No-op for untyped property updates
        }

        override fun eventProperty(property: String, value: Boolean) {
            when (property) {
                "pause" -> _state.value = _state.value.copy(isPaused = value)
                "paused-for-cache" -> _state.value = _state.value.copy(isBuffering = value)
                "seekable" -> _state.value = _state.value.copy(isSeekable = value)
            }
        }

        override fun eventProperty(property: String, value: Double) {
            when (property) {
                "time-pos" -> _state.value = _state.value.copy(positionSec = value.coerceAtLeast(0.0))
                "duration" -> _state.value = _state.value.copy(durationSec = value.coerceAtLeast(0.0))
                "speed" -> _state.value = _state.value.copy(speed = value)
                "container-fps" -> _state.value = _state.value.copy(containerFps = value)
                "estimated-vf-fps" -> _state.value = _state.value.copy(estimatedOutputFps = value)
            }
        }

        override fun eventProperty(property: String, value: Long) {
            when (property) {
                "video-params/w" -> _state.value = _state.value.copy(videoWidth = value.toInt())
                "video-params/h" -> _state.value = _state.value.copy(videoHeight = value.toInt())
            }
        }

        override fun eventProperty(property: String, value: String) {
            if (property == "video-params/gamma") {
                val isNativeHdr = value.equals("pq", ignoreCase = true) ||
                    value.equals("hlg", ignoreCase = true)
                if (_state.value.isSourceHdr != isNativeHdr) {
                    _state.value = _state.value.copy(isSourceHdr = isNativeHdr)
                    applyAutoHdrInternal()
                }
            }
        }
    }

    @Synchronized
    fun initialize(
        smoothMotion60fps: Boolean,
        upscalerMode: UpscalerMode,
        autoHdrEnabled: Boolean
    ) {
        if (mpv != null) return
        ShaderAssetManager.ensureShadersExtracted(context)

        val instance = MPVLib.create(context.applicationContext) ?: return
        instance.setOptionString("vo", "gpu-next")
        instance.setOptionString("gpu-context", "android")
        instance.setOptionString("opengl-es", "yes")
        // mediacodec-copy lets libplacebo run GLSL upscalers & inverse tone mapping on hardware-decoded frames
        instance.setOptionString("hwdec", "mediacodec-copy,mediacodec")
        instance.setOptionString("hwdec-codecs", "all")
        instance.setOptionString("ao", "audiotrack,opensles")
        instance.setOptionString("keep-open", "yes")
        instance.setOptionString("cache", "yes")
        instance.setOptionString("demuxer-max-bytes", "64MiB")
        instance.setOptionString("demuxer-max-back-bytes", "24MiB")
        instance.setOptionString("network-timeout", "15")
        instance.setOptionString("tls-verify", "no")
        instance.setOptionString("user-agent", "VLC/3.0.21 LibVLC/3.0.21")
        instance.setOptionString("scale", "ewa_lanczossharp")
        instance.setOptionString("cscale", "bilinear")
        instance.setOptionString("dscale", "mitchell")
        instance.setOptionString("osd-font-size", "34")
        instance.setOptionString("sub-auto", "fuzzy")

        instance.init()
        instance.addObserver(observer)

        instance.observeProperty("time-pos", MPVLib.MpvFormat.MPV_FORMAT_DOUBLE)
        instance.observeProperty("duration", MPVLib.MpvFormat.MPV_FORMAT_DOUBLE)
        instance.observeProperty("pause", MPVLib.MpvFormat.MPV_FORMAT_FLAG)
        instance.observeProperty("paused-for-cache", MPVLib.MpvFormat.MPV_FORMAT_FLAG)
        instance.observeProperty("seekable", MPVLib.MpvFormat.MPV_FORMAT_FLAG)
        instance.observeProperty("speed", MPVLib.MpvFormat.MPV_FORMAT_DOUBLE)
        instance.observeProperty("container-fps", MPVLib.MpvFormat.MPV_FORMAT_DOUBLE)
        instance.observeProperty("estimated-vf-fps", MPVLib.MpvFormat.MPV_FORMAT_DOUBLE)
        instance.observeProperty("video-params/w", MPVLib.MpvFormat.MPV_FORMAT_INT64)
        instance.observeProperty("video-params/h", MPVLib.MpvFormat.MPV_FORMAT_INT64)
        instance.observeProperty("video-params/gamma", MPVLib.MpvFormat.MPV_FORMAT_STRING)

        mpv = instance
        _state.value = _state.value.copy(
            isInitialized = true,
            smoothMotion60fps = smoothMotion60fps,
            upscalerMode = upscalerMode,
            autoHdrEnabled = autoHdrEnabled
        )

        setSmoothMotion(smoothMotion60fps)
        setUpscaler(upscalerMode)
        setAutoHdr(autoHdrEnabled)
    }

    @Synchronized
    fun attachSurface(surface: Surface) {
        val m = mpv ?: return
        m.attachSurface(surface)
        m.setPropertyString("vid", "auto")
        surfaceAttached = true

        val url = pendingUrl
        if (!url.isNullOrBlank()) {
            pendingUrl = null
            loadMediaInternal(url, pendingAudioUrl, pendingSubUrls, pendingStartSec, pendingTitle)
        }
    }

    @Synchronized
    fun setSurfaceSize(width: Int, height: Int) {
        if (width > 0 && height > 0) {
            runCatching { mpv?.setPropertyString("android-surface-size", "${width}x$height") }
        }
    }

    @Synchronized
    fun detachSurface() {
        val m = mpv ?: return
        surfaceAttached = false
        runCatching { m.setPropertyString("vid", "no") }
        runCatching { m.detachSurface() }
    }

    @Synchronized
    fun loadMedia(
        url: String,
        title: String = "",
        audioUrl: String? = null,
        subtitleUrls: List<String> = emptyList(),
        startSeconds: Double = 0.0
    ) {
        if (!surfaceAttached || mpv == null) {
            pendingUrl = url
            pendingTitle = title
            pendingAudioUrl = audioUrl
            pendingSubUrls = subtitleUrls
            pendingStartSec = startSeconds
            _state.value = _state.value.copy(title = title.ifBlank { url }, isBuffering = true, errorText = null)
            return
        }
        loadMediaInternal(url, audioUrl, subtitleUrls, startSeconds, title)
    }

    private fun loadMediaInternal(
        url: String,
        audioUrl: String?,
        subtitleUrls: List<String>,
        startSeconds: Double,
        title: String
    ) {
        val m = mpv ?: return
        pendingSubUrls = subtitleUrls
        _state.value = _state.value.copy(
            title = title.ifBlank { url },
            positionSec = startSeconds.coerceAtLeast(0.0),
            durationSec = 0.0,
            isBuffering = true,
            errorText = null
        )

        runCatching {
            if (startSeconds > 1.0) {
                m.setPropertyString("start", "+${"%.2f".format(startSeconds)}")
            } else {
                m.setPropertyString("start", "none")
            }

            if (!audioUrl.isNullOrBlank()) {
                m.setPropertyString("audio-files", audioUrl)
            } else {
                m.setPropertyString("audio-files", "")
            }

            m.setPropertyBoolean("pause", false)
            m.setPropertyDouble("speed", 1.0)
            m.command(arrayOf("loadfile", url, "replace"))
        }.onFailure { err ->
            _state.value = _state.value.copy(isBuffering = false, errorText = err.message)
        }
    }

    fun setSmoothMotion(enabled: Boolean) {
        _state.value = _state.value.copy(smoothMotion60fps = enabled)
        val m = mpv ?: return
        runCatching {
            if (enabled) {
                m.setPropertyString("video-sync", "display-resample")
                m.setPropertyBoolean("interpolation", true)
                m.setPropertyString("tscale", "oversample")
            } else {
                m.setPropertyBoolean("interpolation", false)
                m.setPropertyString("video-sync", "audio")
            }
        }
    }

    fun setUpscaler(mode: UpscalerMode) {
        _state.value = _state.value.copy(upscalerMode = mode)
        val m = mpv ?: return
        runCatching {
            m.command(arrayOf("change-list", "glsl-shaders", "clr", ""))
            val paths = ShaderAssetManager.getShaderPathsForMode(context, mode)
            for (p in paths) {
                m.command(arrayOf("change-list", "glsl-shaders", "append", p))
            }
            m.setPropertyString(
                "scale",
                if (mode == UpscalerMode.OFF) "spline36" else "ewa_lanczossharp"
            )
        }
    }

    fun setAutoHdr(enabled: Boolean) {
        _state.value = _state.value.copy(autoHdrEnabled = enabled)
        applyAutoHdrInternal()
    }

    private fun applyAutoHdrInternal() {
        val m = mpv ?: return
        val enabled = _state.value.autoHdrEnabled
        val isNativeHdr = _state.value.isSourceHdr
        runCatching {
            if (isNativeHdr) {
                // Native HDR10/HLG: pass HDR colorspace hint, NEVER double-process with inverse tone mapping
                m.setPropertyBoolean("target-colorspace-hint", true)
                m.setPropertyBoolean("inverse-tone-mapping", false)
            } else if (enabled) {
                // Auto HDR: lift SDR -> HDR using libplacebo inverse tone mapping
                m.setPropertyBoolean("target-colorspace-hint", true)
                m.setPropertyBoolean("inverse-tone-mapping", true)
                m.setPropertyString("tone-mapping", "bt.2446a")
            } else {
                m.setPropertyBoolean("inverse-tone-mapping", false)
                m.setPropertyBoolean("target-colorspace-hint", false)
            }
        }
    }

    fun setPaused(paused: Boolean) {
        runCatching { mpv?.setPropertyBoolean("pause", paused) }
    }

    fun togglePause(): Boolean {
        val next = !_state.value.isPaused
        setPaused(next)
        return next
    }

    fun seekAbsolute(seconds: Double) {
        val clamped = seconds.coerceAtLeast(0.0)
        runCatching {
            mpv?.command(arrayOf("seek", "%.2f".format(clamped), "absolute"))
        }
    }

    fun seekRelative(deltaSec: Double) {
        runCatching {
            mpv?.command(arrayOf("seek", "%.1f".format(deltaSec), "relative"))
        }
    }

    fun setSpeed(speed: Double) {
        val clamped = speed.coerceIn(0.5, 2.0)
        runCatching { mpv?.setPropertyDouble("speed", clamped) }
    }

    fun selectAudioTrack(trackId: Int) {
        runCatching {
            mpv?.setPropertyString("aid", if (trackId <= 0) "no" else trackId.toString())
            refreshTracks()
        }
    }

    fun selectSubtitleTrack(trackId: Int) {
        runCatching {
            mpv?.setPropertyString("sid", if (trackId <= 0) "no" else trackId.toString())
            refreshTracks()
        }
    }

    fun showOsdMessage(text: String, durationMs: Int = 3500) {
        runCatching {
            mpv?.command(arrayOf("show-text", text, durationMs.toString()))
        }
    }

    fun stopPlayback() {
        pendingUrl = null
        runCatching { mpv?.command(arrayOf("stop")) }
    }

    fun refreshTracks() {
        val m = mpv ?: return
        val count = runCatching { m.getPropertyInt("track-list/count") }.getOrNull() ?: 0
        val audio = mutableListOf<MediaTrack>()
        val subs = mutableListOf<MediaTrack>()

        for (i in 0 until count) {
            val type = runCatching { m.getPropertyString("track-list/$i/type") }.getOrNull() ?: continue
            val id = runCatching { m.getPropertyInt("track-list/$i/id") }.getOrNull() ?: continue
            val title = runCatching { m.getPropertyString("track-list/$i/title") }.getOrNull().orEmpty()
            val lang = runCatching { m.getPropertyString("track-list/$i/lang") }.getOrNull().orEmpty()
            val codec = runCatching { m.getPropertyString("track-list/$i/codec") }.getOrNull().orEmpty()
            val selected = runCatching { m.getPropertyBoolean("track-list/$i/selected") }.getOrNull() ?: false

            val track = MediaTrack(id, title, lang, codec, selected)
            when (type) {
                "audio" -> audio.add(track)
                "sub" -> subs.add(track)
            }
        }

        _state.value = _state.value.copy(audioTracks = audio, subtitleTracks = subs)
    }

    private fun refreshVideoInfo() {
        val m = mpv ?: return
        val w = runCatching { m.getPropertyInt("video-params/w") }.getOrNull() ?: _state.value.videoWidth
        val h = runCatching { m.getPropertyInt("video-params/h") }.getOrNull() ?: _state.value.videoHeight
        val gamma = runCatching { m.getPropertyString("video-params/gamma") }.getOrNull().orEmpty()
        val isHdr = gamma.equals("pq", ignoreCase = true) || gamma.equals("hlg", ignoreCase = true)
        _state.value = _state.value.copy(videoWidth = w, videoHeight = h, isSourceHdr = isHdr)
    }

    @Synchronized
    fun destroy() {
        val m = mpv ?: return
        mpv = null
        surfaceAttached = false
        runCatching { m.removeObserver(observer) }
        runCatching { m.detachSurface() }
        runCatching { m.destroy() }
    }
}
