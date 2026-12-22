package com.rtxiptv.lite.ui.theme

import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.darkColorScheme
import androidx.compose.runtime.Composable
import androidx.compose.ui.graphics.Color

val BgBase = Color(0xFF0B0F14)
val BgPanel = Color(0xFF131922)
val BgCard = Color(0xFF1A222E)
val BorderSubtle = Color(0xFF283244)
val NvidiaGreen = Color(0xFF76B900)
val NvidiaGreenBright = Color(0xFFB4F03C)
val TextPrimary = Color(0xFFF1F5F9)
val TextSecondary = Color(0xFF9AA4B2)
val DangerRed = Color(0xFFEF4444)
val WarnAmber = Color(0xFFF59E0B)

private val DarkScheme = darkColorScheme(
    primary = NvidiaGreen,
    onPrimary = Color(0xFF0A0D06),
    primaryContainer = Color(0xFF203308),
    onPrimaryContainer = NvidiaGreenBright,
    secondary = Color(0xFF60A5FA),
    background = BgBase,
    onBackground = TextPrimary,
    surface = BgPanel,
    onSurface = TextPrimary,
    surfaceVariant = BgCard,
    onSurfaceVariant = TextSecondary,
    outline = BorderSubtle,
    error = DangerRed
)

@Composable
fun RtxIptvTheme(content: @Composable () -> Unit) {
    MaterialTheme(
        colorScheme = DarkScheme,
        content = content
    )
}
