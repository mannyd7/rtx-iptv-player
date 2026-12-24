// Cloudflare Workers configuration for RTX IPTV Watch Party Sync Relay
// Uses SQLite-backed Durable Objects + WebSocket Hibernation (100% Free Plan compatible)
export default {
  name: "rtx-iptv-relay",
  main: "src/index.js",
  compatibility_date: "2026-12-24",
  observability: {
    enabled: true,
    traces: {
      enabled: true
    }
  },
  durable_objects: {
    bindings: [
      {
        name: "WATCH_PARTY_ROOM",
        class_name: "WatchPartyRoom"
      }
    ]
  },
  migrations: [
    {
      tag: "v1",
      new_sqlite_classes: ["WatchPartyRoom"]
    }
  ]
};
