import { useCallback, useEffect, useMemo, useState } from 'react'
import type { ReelMoment } from '../types'

/// The two players a recording can be in (a <video>, a YouTube embed) behind
/// the few calls the highlights need. ready is false until YouTube's
/// handshake has happened - its methods do not exist before that.
export interface FootagePlayer {
  ready: () => boolean
  time: () => number
  duration: () => number
  ended: () => boolean
  play: (fromSec: number) => void
  pause: () => void
}

const POLL_MS = 250
// YouTube may land a few seconds before the asked-for spot (it seeks to a
// keyframe), and keeps reporting the old position until it gets there.
const EARLY_SEC = 6
// Further out than this means the viewer dragged the scrubber: the video is
// theirs again.
const LEFT_SEC = 8
// Less footage than this is a moment the recording missed (a restart's gap).
const MIN_WINDOW_SEC = 2

/// Plays only the key moments of a recording, one after the other - the
/// post-game review, but on footage that is still there tomorrow.
export function useHighlights(reel: ReelMoment[], videoFor: (gameSec: number) => number, clockKey: unknown, player: FootagePlayer) {
  // A fresh object per move, so asking for the same moment again replays it.
  const [playing, setPlaying] = useState<{ index: number } | null>(null)

  const windows = useMemo(() => reel
    .map(m => ({ ...m, from: videoFor(m.startSec), to: videoFor(m.endSec) }))
    .filter(w => w.to - w.from >= MIN_WINDOW_SEC),
  [reel, clockKey]) // eslint-disable-line react-hooks/exhaustive-deps

  const stop = useCallback(() => setPlaying(null), [])

  useEffect(() => {
    if (!playing) return
    const w = windows[playing.index]
    if (!w) { setPlaying(null); return }
    let sought = false
    let settled = false
    const next = () => {
      const index = playing.index + 1
      const length = player.duration()
      if (index < windows.length && !(length > 0 && windows[index].from >= length - 1)) { setPlaying({ index }); return }
      player.pause()
      setPlaying(null)
    }
    const tick = () => {
      if (!player.ready()) return
      if (!sought) { sought = true; player.play(w.from); return }
      const t = player.time()
      if (!settled) {
        settled = t >= w.from - EARLY_SEC && t < w.to
        return
      }
      if (player.ended()) next()
      else if (t < w.from - LEFT_SEC || t > w.to + LEFT_SEC) setPlaying(null)
      else if (t >= w.to) next()
    }
    tick()
    const timer = window.setInterval(tick, POLL_MS)
    return () => window.clearInterval(timer)
    // player reads refs, so any render's copy of it is current.
  }, [playing, windows]) // eslint-disable-line react-hooks/exhaustive-deps

  return {
    windows,
    index: playing?.index ?? null,
    totalSec: windows.reduce((sum, w) => sum + w.to - w.from, 0),
    go: (index: number) => setPlaying({ index }),
    stop,
  }
}
