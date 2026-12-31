# Decisions — ui/watch-highlights

## 2026-12-31 — The post-game review, on demand, from the recording

Ben: the review the agent shows after a game appears once; miss it and there
is no way back to it, and he does not want to record it himself. He wants
only the key moments.

- "Watch highlights" under the footage plays the same `/reel` moments the
  agent walks, back to back, on whatever footage the match has (tracker mp4,
  YouTube upload, full-game render). No new video is made or stored and the
  API is unchanged, so past games with footage have it too.
- Deaths stay in: it is the review, not a montage.
- Times go through the recording's clock map. A moment that falls in a
  recording gap is left out rather than played as a stub.
- Taking the video elsewhere (scrubbing, a marker, a moment in the list) ends
  the highlights; pausing does not. After the last moment the video pauses.
- Not in the desktop review window: its bridge does not allow `/reel`, and
  its YouTube player has no clock to read. That needs an agent release.

## 2026-12-31 — The replay version is what Ben meant; every game gets one

Asked which he wanted, Ben described the review in the client: Riot's replay,
camera on him, skipping between his kills and deaths. Ruben: every game by
default, and the recording button above stays.

- A `highlights` render job films the `/reel` windows on the render box and
  joins them into one mp4 (`-c copy`: same capture settings throughout). The
  page leads with it; Download is there so it can go on a channel by hand.
- Automatic for games finished in the last 7 days, every account; older ones
  with a replay on request. Claimed after clips and full renders.
- Across accounts the newest game goes first (31 Dec, same day): account by
  account put Ben's fifteen behind everyone else's week. The agent orders them,
  since each account's queue only knows its own games.
- Only offered to an agent that sends `kinds=...highlights`: an older one
  would upload the windows as clips over the real ones.
- Uploaded in 32 MB pieces. One PUT per file is what the proxy cuts off after
  ~60s and Cloudflare refuses past 100 MB. The VOD endpoints share the code.
- A moment the replay cannot show is left out of the video; it only fails when
  none could be filmed.
- Kept 14 days, and first out under storage pressure: something made for every
  game must not push out clips or renders somebody asked for.
- Tested with the agent's mock render against a real tracker. Filming from a
  real replay uses the clip path unchanged, apart from waiting for the moment's
  start so joined moments do not repeat footage.
