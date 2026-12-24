package com.rtxiptv.lite.party

import android.app.Notification
import android.app.NotificationChannel
import android.app.NotificationManager
import android.app.PendingIntent
import android.app.Service
import android.content.Context
import android.content.Intent
import android.content.pm.ServiceInfo
import android.os.Build
import android.os.IBinder
import androidx.core.app.NotificationCompat
import com.rtxiptv.lite.MainActivity
import com.rtxiptv.lite.R

/**
 * Lightweight Foreground Service that keeps an Android-hosted Watch Party WebSocket alive
 * even when the user switches to Discord or another app.
 */
class WatchPartyHostService : Service() {

    companion object {
        private const val CHANNEL_ID = "rtx_iptv_watch_party_host"
        private const val NOTIF_ID = 4201
        private const val EXTRA_ROOM = "room"

        fun start(context: Context, roomCode: String) {
            val intent = Intent(context, WatchPartyHostService::class.java).apply {
                putExtra(EXTRA_ROOM, roomCode)
            }
            runCatching {
                if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.O) {
                    context.startForegroundService(intent)
                } else {
                    context.startService(intent)
                }
            }
        }

        fun stop(context: Context) {
            runCatching {
                context.stopService(Intent(context, WatchPartyHostService::class.java))
            }
        }
    }

    override fun onBind(intent: Intent?): IBinder? = null

    override fun onStartCommand(intent: Intent?, flags: Int, startId: Int): Int {
        val room = intent?.getStringExtra(EXTRA_ROOM).orEmpty().ifBlank { "LIVE" }
        ensureChannel()
        val notification = buildNotification(room)
        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.Q) {
            startForeground(NOTIF_ID, notification, ServiceInfo.FOREGROUND_SERVICE_TYPE_MEDIA_PLAYBACK)
        } else {
            startForeground(NOTIF_ID, notification)
        }
        return START_STICKY
    }

    private fun ensureChannel() {
        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.O) {
            val mgr = getSystemService(NotificationManager::class.java)
            val channel = NotificationChannel(
                CHANNEL_ID,
                "Watch Party Host",
                NotificationManager.IMPORTANCE_LOW
            ).apply {
                description = "Keeps your hosted Watch Party room connected in the background"
            }
            mgr.createNotificationChannel(channel)
        }
    }

    private fun buildNotification(roomCode: String): Notification {
        val launchIntent = Intent(this, MainActivity::class.java).apply {
            flags = Intent.FLAG_ACTIVITY_SINGLE_TOP or Intent.FLAG_ACTIVITY_CLEAR_TOP
        }
        val pi = PendingIntent.getActivity(
            this,
            0,
            launchIntent,
            PendingIntent.FLAG_UPDATE_CURRENT or PendingIntent.FLAG_IMMUTABLE
        )
        return NotificationCompat.Builder(this, CHANNEL_ID)
            .setSmallIcon(R.mipmap.ic_launcher)
            .setContentTitle("Hosting Watch Party • $roomCode")
            .setContentText("Friends are synced to your playback. Tap to return.")
            .setOngoing(true)
            .setContentIntent(pi)
            .build()
    }
}
