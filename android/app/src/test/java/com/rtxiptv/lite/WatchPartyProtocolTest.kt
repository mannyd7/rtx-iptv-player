package com.rtxiptv.lite

import com.rtxiptv.lite.jellyfin.JellyfinApiClient
import com.rtxiptv.lite.party.PartyWireMessage
import com.rtxiptv.lite.party.SyncCorrection
import com.rtxiptv.lite.party.WatchPartyClient
import com.rtxiptv.lite.updater.AppUpdater
import org.junit.Assert.assertEquals
import org.junit.Assert.assertNotNull
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Test

class WatchPartyProtocolTest {

    @Test
    fun parsesDiscordAndDeepLinkInvites() {
        val discord = WatchPartyClient.parseInviteLink("https://bright-fox.trycloudflare.com/join/ab12cd")
        assertNotNull(discord)
        assertEquals("https://bright-fox.trycloudflare.com", discord!!.baseHttpUrl)
        assertEquals("AB12CD", discord.roomCode)

        val deep = WatchPartyClient.parseInviteLink(
            "rtxiptv://join?endpoint=https%3A%2F%2Fbright-fox.trycloudflare.com&room=XY9988"
        )
        assertNotNull(deep)
        assertEquals("https://bright-fox.trycloudflare.com", deep!!.baseHttpUrl)
        assertEquals("XY9988", deep.roomCode)

        val lan = WatchPartyClient.parseInviteLink("http://192.168.1.42:54321/join/ROOM42")
        assertNotNull(lan)
        assertEquals("http://192.168.1.42:54321", lan!!.baseHttpUrl)
        assertEquals("ROOM42", lan.roomCode)

        assertNull(WatchPartyClient.parseInviteLink("not a link"))
    }

    @Test
    fun deserializesPcServerWelcomeSnapshot() {
        // Exact camelCase JSON emitted by Windows PC WatchPartyServer.cs
        val pcJson = """
            {
              "type": "welcome",
              "seq": 4,
              "serverTimeMs": 1766400000000,
              "memberId": "a1b2c3d4",
              "sender": "HostPC",
              "roomCode": "K9M2PQ",
              "allowAnyoneControl": false,
              "isPaused": false,
              "positionSec": 124.5,
              "media": {
                "kind": "youtube",
                "title": "Tournament Finals",
                "url": "https://www.youtube.com/watch?v=dQw4w9WgXcQ",
                "fallbackProxyPath": "/proxy/K9M2PQ/deadbeef1234",
                "fallbackAudioProxyPath": "/proxy-audio/K9M2PQ/deadbeef1234",
                "subtitlePaths": [],
                "mediaKey": "deadbeef1234"
              }
            }
        """.trimIndent()

        val msg = WatchPartyClient.json.decodeFromString<PartyWireMessage>(pcJson)
        assertEquals("welcome", msg.type)
        assertEquals("K9M2PQ", msg.roomCode)
        assertEquals(124.5, msg.positionSec, 0.001)
        assertNotNull(msg.media)
        assertEquals("youtube", msg.media!!.kind)
        assertEquals("/proxy/K9M2PQ/deadbeef1234", msg.media!!.fallbackProxyPath)
        assertEquals("/proxy-audio/K9M2PQ/deadbeef1234", msg.media!!.fallbackAudioProxyPath)
    }

    @Test
    fun threeTierDriftCorrectionWorks() {
        val now = 1_000_000L

        // Within 180ms -> speed 1.0
        val (_, small) = WatchPartyClient.computeDriftCorrection(
            serverPositionSec = 100.0,
            serverTimeMs = now,
            serverPaused = false,
            localPositionSec = 100.05,
            clockOffsetMs = 0L,
            nowMs = now
        )
        assertTrue(small is SyncCorrection.AdjustSpeed && (small.speed == 1.0))

        // Behind by 1.0s -> speed up slightly (> 1.0x)
        val (_, mid) = WatchPartyClient.computeDriftCorrection(
            serverPositionSec = 100.0,
            serverTimeMs = now,
            serverPaused = false,
            localPositionSec = 99.0,
            clockOffsetMs = 0L,
            nowMs = now
        )
        assertTrue(mid is SyncCorrection.AdjustSpeed && mid.speed > 1.01 && mid.speed <= 1.06)

        // Behind by 5.0s -> hard seek to 100.0
        val (_, large) = WatchPartyClient.computeDriftCorrection(
            serverPositionSec = 100.0,
            serverTimeMs = now,
            serverPaused = false,
            localPositionSec = 95.0,
            clockOffsetMs = 0L,
            nowMs = now
        )
        assertTrue(large is SyncCorrection.HardSeek && large.targetSec == 100.0)
    }

    @Test
    fun normalizesJellyfinUrlsAndComparesOtaVersions() {
        assertEquals(
            "https://jellyfin.example.com",
            JellyfinApiClient.normalizeServerUrl("https://jellyfin.example.com/web/#/home")
        )
        assertTrue(AppUpdater.compareVersions("v1.1.0", "1.0.0") > 0)
        assertTrue(AppUpdater.compareVersions("1.0.1", "1.0.0") > 0)
        assertEquals(0, AppUpdater.compareVersions("v1.0.0", "1.0.0"))
        assertTrue(AppUpdater.compareVersions("1.0.0", "1.2.0") < 0)
        assertEquals("owner/repo", AppUpdater.normalizeRepoSlug("https://github.com/owner/repo.git"))
    }
}
