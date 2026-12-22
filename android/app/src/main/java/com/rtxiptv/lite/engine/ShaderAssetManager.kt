package com.rtxiptv.lite.engine

import android.content.Context
import com.rtxiptv.lite.data.UpscalerMode
import java.io.File

object ShaderAssetManager {
    private val SHADER_FILES = listOf(
        "CAS-scaled.glsl",
        "FSRCNNX_x2_8-0-4-1.glsl",
        "ArtCNN_C4F16.glsl"
    )

    fun ensureShadersExtracted(context: Context): File {
        val dir = File(context.cacheDir, "shaders")
        if (!dir.exists()) dir.mkdirs()

        for (fileName in SHADER_FILES) {
            val outFile = File(dir, fileName)
            if (!outFile.exists() || outFile.length() == 0L) {
                runCatching {
                    context.assets.open("shaders/$fileName").use { input ->
                        outFile.outputStream().use { output ->
                            input.copyTo(output)
                        }
                    }
                }
            }
        }
        return dir
    }

    fun getShaderPathsForMode(context: Context, mode: UpscalerMode): List<String> {
        val dir = ensureShadersExtracted(context)
        val names = when (mode) {
            UpscalerMode.OFF -> emptyList()
            UpscalerMode.CAS -> listOf("CAS-scaled.glsl")
            UpscalerMode.FSRCNNX -> listOf("FSRCNNX_x2_8-0-4-1.glsl", "CAS-scaled.glsl")
            UpscalerMode.ARTCNN -> listOf("ArtCNN_C4F16.glsl")
        }
        return names.mapNotNull { name ->
            val f = File(dir, name)
            if (f.exists() && f.length() > 0L) f.absolutePath else null
        }
    }
}
