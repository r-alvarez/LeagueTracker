import { useEffect, useMemo, useRef, useState } from 'react'
import { account } from '../account'
import { Area, AreaChart, ResponsiveContainer, Tooltip, XAxis, YAxis } from 'recharts'
import { api } from '../api'
import { reviewHost } from '../reviewHost'
import { clock } from './TimeLink'
import { clockMapper } from '../vodClock'
import { useHighlights } from './useHighlights'
import type { FullGameStatus, MapMoment, ReelMoment, VodStatus } from '../types'

const youtubeId = (url: string) => /(?:youtu\.be\/|[?&]v=|shorts\/)([A-Za-z0-9_-]{11})/.exec(url)?.[1] ?? null

const glyph = (m: MapMoment) => (m.kind === 'death' ? '✖' : m.kind === 'fight' ? '⚡' : m.kind === 'ult' ? 'R' : '⚔')
// Kills read as wins, deaths as losses; fights carry their own tone (a drawn
// 3v3 is neither) so the strip stays honest about how each fight went.
const markerColour = (m: MapMoment) =>
  m.kind === 'death' || m.tone === 'loss' ? 'var(--loss, #e5484d)'
  : m.tone === 'neutral' ? 'var(--muted, #9aa4af)'
  : 'var(--win, #30a46c)'

const youtubeOrigin = 'https://www.youtube.com'

export type FootageSource = 'recorded' | 'youtube' | 'render' | 'pending' | 'none'

// What the Footage tab can show, in the order it prefers: the tracker's own
// mp4, the player's YouTube upload, the replay-rendered full game.
export function footageSource(vod: VodStatus | null, fullGame: FullGameStatus | null): FootageSource {
  if (vod?.exists) return 'recorded'
  if (vod?.youtubeUrl && youtubeId(vod.youtubeUrl)) return 'youtube'
  if (fullGame?.state === 'done') return 'render'
  if (vod?.meta) return 'pending'
  return 'none'
}

interface ApmTooltipProps {
  active?: boolean
  payload?: Array<{ payload: { gameClock: string; apm: number } }>
}

function ApmTooltip({ active, payload }: ApmTooltipProps) {
  if (!active || !payload?.length) return null
  const p = payload[0].payload
  return (
    <div className="viz-tooltip">
      <div className="v">{p.apm} APM</div>
      <div className="l">{p.gameClock} · click to jump</div>
    </div>
  )
}

// The game as it was played: the recording, a hand-linked YouTube upload,
// or the replay render, seeking to whatever moment the stage has selected
// through the recording's clock map. The APM line rides under it.
export default function FootageView({ matchId, vod, onVodChange, fullGame, onFullGameChange, canManage, moment, moments, durationSec, seekKey, active, onJump, replayHighlights }: {
  matchId: string
  vod: VodStatus | null
  onVodChange: (v: VodStatus) => void
  fullGame: FullGameStatus | null
  onFullGameChange: (f: FullGameStatus | null) => void
  canManage: boolean
  moment: MapMoment | null
  moments: MapMoment[]
  durationSec: number
  seekKey: number
  active: boolean
  onJump: (timeSec: number) => void
  /** The replay version is on the page too; this button says which it is. */
  replayHighlights: boolean
}) {
  const [linkDraft, setLinkDraft] = useState('')
  const [videoDuration, setVideoDuration] = useState<number | null>(null)
  const videoRef = useRef<HTMLVideoElement | null>(null)
  const youtubeRef = useRef<HTMLIFrameElement | null>(null)
  // The readings exist only on the API script's player, not the desktop
  // window's hand-made one.
  const ytPlayerRef = useRef<{
    seekTo: (s: number, allowAhead: boolean) => void; playVideo: () => void; pauseVideo: () => void
    getCurrentTime?: () => number; getDuration?: () => number; getPlayerState?: () => number
  } | null>(null)
  const seenSeek = useRef(0)
  const lastPositionWrite = useRef(0)
  const [playbackRate, setPlaybackRate] = useState(1)
  const [playbackError, setPlaybackError] = useState(false)
  const [youtubeFallback, setYoutubeFallback] = useState<'silent' | 'refused' | null>(null)
  const [youtubeAttempt, setYoutubeAttempt] = useState(0)
  const source = footageSource(vod, fullGame)
  const playable = source === 'recorded' || source === 'youtube' || source === 'render'
  const [reel, setReel] = useState<ReelMoment[]>([])

  // The desktop review window's bridge does not carry this call.
  useEffect(() => {
    setReel([])
    if (!playable || reviewHost.desktop) return
    let cancelled = false
    api.reel(matchId).then(r => { if (!cancelled) setReel(r) }).catch(() => undefined)
    return () => { cancelled = true }
  }, [matchId, playable])

  const interpolate = useMemo(() => clockMapper(vod?.meta?.clockMap), [vod])

  const ytId = vod?.youtubeUrl ? youtubeId(vod.youtubeUrl) : null

  // Raw postMessage commands are ignored until YouTube's API handshake has
  // happened - the official iframe_api script does it and hands back a
  // player whose seekTo/playVideo actually work.
  useEffect(() => {
    if (reviewHost.desktop || source !== 'youtube' || !ytId) return
    let cancelled = false
    const w = window as unknown as { YT?: { Player: new (el: HTMLIFrameElement) => unknown }; onYouTubeIframeAPIReady?: () => void }
    const create = () => {
      if (cancelled || !youtubeRef.current || !w.YT) return
      ytPlayerRef.current = new w.YT.Player(youtubeRef.current) as typeof ytPlayerRef.current
    }
    if (w.YT?.Player) {
      create()
    } else {
      const previous = w.onYouTubeIframeAPIReady
      w.onYouTubeIframeAPIReady = () => { previous?.(); create() }
      if (!document.querySelector('script[src*="youtube.com/iframe_api"]')) {
        const script = document.createElement('script')
        script.src = 'https://www.youtube.com/iframe_api'
        document.head.appendChild(script)
      }
    }
    return () => { cancelled = true; ytPlayerRef.current = null }
  }, [source, ytId])

  // The review window loads no remote code - its CSP keeps scripts to the app
  // itself - so it performs YouTube's handshake by hand: tell the embed to
  // listen, then send it the same commands the API script would. The embed
  // only answers once it has loaded, so its first reply doubles as proof this
  // PC can reach YouTube at all; silence means the link is all we can offer,
  // and so does a player that answers only to refuse the video.
  // (No origin= on the embed here: the window's own origin is a private host
  // name, and the player then addresses its replies somewhere we never hear.)
  useEffect(() => {
    if (!reviewHost.desktop || source !== 'youtube' || !ytId) return
    setYoutubeFallback(null)
    let answered = false
    const post = (message: object) => youtubeRef.current?.contentWindow?.postMessage(JSON.stringify(message), youtubeOrigin)
    const command = (func: string, args: unknown[] = []) => post({ event: 'command', func, args, id: 1, channel: 'widget' })
    ytPlayerRef.current = {
      seekTo: (seconds, allowAhead) => command('seekTo', [seconds, allowAhead]),
      playVideo: () => command('playVideo'),
      pauseVideo: () => command('pauseVideo'),
    }
    const onMessage = (e: MessageEvent) => {
      if (e.origin !== youtubeOrigin || !youtubeRef.current || e.source !== youtubeRef.current.contentWindow) return
      answered = true
      let message: { event?: string } = {}
      try { message = JSON.parse(String(e.data)) } catch { /* The player sends housekeeping frames too. */ }
      if (message.event === 'onError') setYoutubeFallback('refused')
    }
    window.addEventListener('message', onMessage)
    const handshake = window.setInterval(() => { if (!answered) post({ event: 'listening', id: 1, channel: 'widget' }) }, 400)
    const grace = window.setTimeout(() => { if (!answered) setYoutubeFallback('silent') }, 12000)
    return () => {
      window.removeEventListener('message', onMessage)
      window.clearInterval(handshake)
      window.clearTimeout(grace)
      ytPlayerRef.current = null
    }
  }, [source, ytId, youtubeAttempt])

  // Without a clock map (a hand-linked upload, or the replay render that
  // starts at the game's 0:00) assume video time is game time.
  const videoFor = (gameSec: number) => Math.max(0, interpolate('gameSec', 'videoSec', gameSec) ?? gameSec)

  const seekTo = (videoSec: number) => {
    if (videoRef.current) {
      videoRef.current.currentTime = videoSec
      void videoRef.current.play().catch(() => undefined)
      return
    }
    const player = ytPlayerRef.current
    if (player?.seekTo) {
      player.seekTo(videoSec, true)
      player.playVideo()
    }
  }

  const highlights = useHighlights(reel, videoFor, interpolate, {
    ready: () => !!(videoRef.current ?? ytPlayerRef.current?.getCurrentTime),
    time: () => videoRef.current?.currentTime ?? ytPlayerRef.current?.getCurrentTime?.() ?? 0,
    duration: () => videoRef.current?.duration || ytPlayerRef.current?.getDuration?.() || 0,
    ended: () => videoRef.current?.ended ?? ytPlayerRef.current?.getPlayerState?.() === 0,
    play: seekTo,
    pause: () => { videoRef.current?.pause(); ytPlayerRef.current?.pauseVideo() },
  })
  const highlight = highlights.index === null ? null : highlights.windows[highlights.index] ?? null

  // Five seconds of approach before the moment. The view stays mounted while
  // another viewer is shown, so a seek waits until this one is on screen -
  // never play sound behind the map - and one seek is honoured once.
  useEffect(() => {
    if (!active || !moment || seekKey === 0 || seenSeek.current === seekKey) return
    seenSeek.current = seekKey
    highlights.stop() // a moment picked by hand plays on past its window
    seekTo(Math.max(0, videoFor(moment.timeSec) - 5))
    // seekKey and active are the triggers; the rest is read at that instant.
  }, [seekKey, active]) // eslint-disable-line react-hooks/exhaustive-deps

  useEffect(() => {
    if (active) return
    highlights.stop()
    videoRef.current?.pause()
    ytPlayerRef.current?.pauseVideo?.()
  }, [active]) // eslint-disable-line react-hooks/exhaustive-deps

  // The strip shares the video's width, so a marker's horizontal position IS
  // its place in the video. Until the file reports its length (a YouTube
  // embed never does) the game's own length stands in - the same assumption
  // the jumps make.
  const stripDuration = videoDuration ?? videoFor(durationSec)
  const markers = moments
    .filter(m => m.kind !== 'objective')
    .map(m => ({ ...m, videoSec: videoFor(m.timeSec) }))
    .filter(m => m.videoSec <= stripDuration)
  const isCurrent = (m: MapMoment) => moment !== null && m.kind === moment.kind && m.timeSec === moment.timeSec

  const ults = moments.filter(m => m.kind === 'ult')
  const ultSummary = ults.length === 0 ? '' : ` · ${ults.length} ult${ults.length === 1 ? '' : 's'}, ${ults.filter(m => m.tone === 'win').length} with a takedown`

  const apmData = (vod?.apm?.apm ?? []).map((apm, i) => {
    const videoSec = i * (vod?.apm?.bucketSec ?? 10)
    return { videoSec, apm, gameClock: clock(interpolate('videoSec', 'gameSec', videoSec) ?? videoSec) }
  })

  const saveLink = (url: string) => {
    void api.setVodLink(matchId, url).then(status => { onVodChange(status); setLinkDraft('') })
  }

  return (
    <div className="footage">
      {reviewHost.desktop && ['recorded', 'render'].includes(source) && <div className="review-actions">
        <button className="action" onClick={() => { if (videoRef.current) videoRef.current.currentTime = Math.max(0, videoRef.current.currentTime - 10) }}>−10 seconds</button>
        <button className="action" onClick={() => { if (videoRef.current) videoRef.current.currentTime = Math.min(videoRef.current.duration, videoRef.current.currentTime + 10) }}>+10 seconds</button>
        <label>Speed <select aria-label="Playback speed" value={playbackRate} onChange={e => { const rate = Number(e.target.value); setPlaybackRate(rate); if (videoRef.current) videoRef.current.playbackRate = rate }}>{[0.5, 0.75, 1, 1.25, 1.5, 2].map(rate => <option key={rate} value={rate}>{rate}×</option>)}</select></label>
      </div>}
      {reviewHost.desktop && playbackError && <p role="alert">This video could not be played. Reopen it from the library, or check your connection for online footage.</p>}
      {source === 'recorded' && (
        <video ref={videoRef} src={vod?.playbackUrl ?? account.apiUrl(`/api/matches/${matchId}/vod`)} poster={vod?.posterUrl ?? account.apiUrl(`/api/matches/${matchId}/vod/thumb`)}
          controls preload="metadata" className="footage-video" onLoadedMetadata={e => {
            setVideoDuration(e.currentTarget.duration)
            setPlaybackError(false)
            e.currentTarget.playbackRate = playbackRate
            if (reviewHost.desktop) {
              const saved = Number(localStorage.getItem(`review-position:${account.current.id}:${matchId}`))
              if (saved > 0 && saved < e.currentTarget.duration - 3) e.currentTarget.currentTime = saved
            }
          }} onTimeUpdate={e => {
            if (reviewHost.desktop && Date.now() - lastPositionWrite.current >= 5000) {
              lastPositionWrite.current = Date.now()
              try { localStorage.setItem(`review-position:${account.current.id}:${matchId}`, String(Math.floor(e.currentTarget.currentTime))) } catch { /* Playback works with full storage too. */ }
            }
          }} onError={() => setPlaybackError(true)} />
      )}
      {source === 'youtube' && ytId && youtubeFallback && (
        <div className="stage-placeholder">
          <b>{youtubeFallback === 'refused' ? 'YouTube won’t play this recording here.' : 'This recording is on YouTube, and this PC can’t reach it.'}</b>
          <p>Keep a local copy to watch here, including when you’re offline.</p>
          <button className="action" type="button" onClick={() => reviewHost.openYouTube?.(vod!.youtubeUrl!)}>Watch on YouTube</button>
          <button className="action" type="button" onClick={() => setYoutubeAttempt(n => n + 1)}>Try again</button>
        </div>
      )}
      {source === 'youtube' && ytId && !youtubeFallback && (
        // The player refuses a request that carries no referrer (error 153),
        // and the review window is a no-referrer document - so this one frame
        // says where it came from, and sends the origin only.
        <iframe key={youtubeAttempt} ref={youtubeRef} referrerPolicy="strict-origin-when-cross-origin"
          src={`${youtubeOrigin}/embed/${ytId}?enablejsapi=1&rel=0&playsinline=1${reviewHost.desktop ? '' : `&origin=${encodeURIComponent(window.location.origin)}`}`}
          title="Game VOD on YouTube" allow="autoplay; encrypted-media; picture-in-picture" allowFullScreen className="footage-video footage-frame" />
      )}
      {source === 'render' && (
        <video ref={videoRef} src={fullGame?.playbackUrl ?? account.apiUrl(`/api/matches/${matchId}/fullgame`)} controls preload="metadata" className="footage-video"
          onLoadedMetadata={e => { setVideoDuration(e.currentTarget.duration); e.currentTarget.playbackRate = playbackRate; setPlaybackError(false) }} onError={() => setPlaybackError(true)} />
      )}
      {source === 'pending' && (
        <div className="stage-placeholder">
          <b>Recorded — the video is on its way.</b>
          It uploads from the player's PC (paced while a game runs) and appears here once processed; the APM line is already in.
          Uploaded it yourself? Paste the link below.
        </div>
      )}
      {source === 'none' && (
        <div className="stage-placeholder">
          <b>No footage for this game.</b>
          {fullGame?.state === 'requested' && 'A full-game render is queued — waiting for the render agent.'}
          {fullGame?.state === 'rendering' && 'Rendering the full game now on the render box…'}
          {fullGame?.state === 'failed' && <span><span className="loss">Render failed:</span> {fullGame.error}</span>}
          {(!fullGame || fullGame.state === 'none') && (canManage
            ? 'With the agent on the gaming PC, the recording lands here and seeks to the moment; a YouTube upload linked below works the same way. The map never needs it.'
            : 'With the agent on the gaming PC, the recording lands here and seeks to the moment. The map never needs it.')}
        </div>
      )}

      {playable && !youtubeFallback && highlights.windows.length > 0 && (
        <div className="highlights">
          {highlight === null || highlights.index === null ? (
            <>
              <button type="button" className="action primary" onClick={() => highlights.go(0)}>{replayHighlights ? '▶ Highlights from this recording' : '▶ Watch highlights'}</button>
              <span className="mut sm-text">
                {highlights.windows.length} key moment{highlights.windows.length === 1 ? '' : 's'} · {clock(Math.round(highlights.totalSec))} — your fights, kills and deaths, back to back
              </span>
            </>
          ) : (
            <>
              <div className="highlights-now" aria-live="polite">
                <span className="mut">{highlights.index + 1} of {highlights.windows.length} · {clock(highlight.timeSec)}</span>
                <b>{highlight.title}</b>
                {highlight.detail && <span className="mut">{highlight.detail}</span>}
              </div>
              <div className="highlights-controls">
                <button type="button" className="action" disabled={highlights.index === 0} onClick={() => highlights.go(highlights.index! - 1)}>Previous</button>
                <button type="button" className="action" onClick={() => highlights.go(highlights.index!)}>Replay</button>
                <button type="button" className="action" disabled={highlights.index === highlights.windows.length - 1} onClick={() => highlights.go(highlights.index! + 1)}>Next</button>
                <button type="button" className="action" title="Leave the highlights; the video carries on from here" onClick={highlights.stop}>Stop highlights</button>
              </div>
            </>
          )}
        </div>
      )}

      {playable && markers.length > 0 && (
        <div className="footage-markers" aria-label="Moments">
          {markers.map(m => (
            <button key={`${m.kind}-${m.timeSec}`} type="button" className={`action footage-marker${isCurrent(m) ? ' active' : ''}`}
              title={`${m.label} at ${clock(m.timeSec)} — click to watch`} style={{ left: `${(m.videoSec / stripDuration) * 100}%`, color: markerColour(m) }}
              onClick={() => onJump(m.timeSec)}>{glyph(m)}</button>
          ))}
        </div>
      )}

      {apmData.length > 1 && (
        <div className="footage-apm">
          <div className="sub-h" style={{ marginBottom: 0 }}>
            Actions per minute <span className="mut">· average {vod?.apm?.averageApm}{ultSummary} · click the line to jump</span>
          </div>
          <ResponsiveContainer width="100%" height={80}>
            <AreaChart data={apmData} margin={{ top: 4, right: 12, bottom: 0, left: 8 }}
              onClick={state => {
                // recharts' click-state typings lag its runtime shape.
                const index = (state as { activeTooltipIndex?: number } | undefined)?.activeTooltipIndex
                if (index !== undefined && apmData[index]) seekTo(apmData[index].videoSec)
              }}>
              <defs>
                <linearGradient id="apmFill" x1="0" y1="0" x2="0" y2="1">
                  <stop offset="0%" stopColor="var(--series-1)" stopOpacity={0.22} />
                  <stop offset="100%" stopColor="var(--series-1)" stopOpacity={0.02} />
                </linearGradient>
              </defs>
              <XAxis dataKey="gameClock" tick={{ fill: 'var(--muted)', fontSize: 11 }} stroke="var(--baseline)" tickLine={false} minTickGap={60} />
              <YAxis hide domain={[0, 'dataMax']} />
              <Tooltip content={<ApmTooltip />} cursor={{ stroke: 'var(--baseline)', strokeWidth: 1 }} />
              <Area type="monotone" dataKey="apm" stroke="var(--series-1)" strokeWidth={2} fill="url(#apmFill)"
                strokeLinejoin="round" strokeLinecap="round" isAnimationActive={false} />
            </AreaChart>
          </ResponsiveContainer>
        </div>
      )}

      <div className="footage-foot">
        {source === 'recorded' && vod?.sizeMb != null && <div className="mut sm-text">{Math.round(vod.sizeMb)} MB {vod.local ? 'on this PC' : 'on the tracker'}</div>}
        {source === 'youtube' && interpolate('videoSec', 'gameSec', 0) === null && <div className="mut sm-text">No recording clock map — jumps assume the video starts at the game's 0:00.</div>}
        {source === 'render' && fullGame && (
          <div className="mut sm-text">
            Replay render · {fullGame.sizeMb} MB{fullGame.renderedUtc && ` · rendered ${new Date(fullGame.renderedUtc).toLocaleDateString()}`}
            {fullGame.keep ? ' · kept' : ' · auto-deleted after the retention window'} · jumps assume the render starts at 0:00
          </div>
        )}
        {canManage && (
          <div className="footage-manage">
            <div className="sub-h">{source === 'recorded' ? 'Recording' : source === 'render' ? 'Replay render' : vod?.youtubeUrl ? 'YouTube link' : 'Link this game'}</div>
            <div className="footage-actions">
              {source !== 'recorded' && (
                <>
                  <input value={linkDraft} onChange={e => setLinkDraft(e.target.value)} placeholder={vod?.youtubeUrl ? 'Replace the YouTube link…' : 'https://youtu.be/…'} aria-label="YouTube link" />
                  <button className="action" disabled={!linkDraft.trim()} onClick={() => saveLink(linkDraft.trim())}>{vod?.youtubeUrl ? 'replace' : 'link'}</button>
                  {vod?.youtubeUrl && <button className="action" onClick={() => saveLink('')}>unlink</button>}
                </>
              )}
              {source === 'recorded' && (
                <button className="action" onClick={() => {
                  if (window.confirm('Delete this VOD from the tracker? The recording on the gaming PC is kept.')) {
                    void api.deleteVod(matchId).then(() => api.vodStatus(matchId).then(onVodChange))
                  }
                }}>delete</button>
              )}
              {source === 'render' && fullGame && (
                <>
                  <button className="action" onClick={() => api.toggleFullGameKeep(matchId).then(onFullGameChange)}>{fullGame.keep ? 'unkeep' : 'keep'}</button>
                  <button className="action" onClick={() => {
                    if (window.confirm('Delete this render? The replay may no longer be re-renderable on a newer patch.')) {
                      void api.deleteFullGame(matchId).then(() => api.fullGameStatus(matchId).then(onFullGameChange))
                    }
                  }}>delete</button>
                </>
              )}
              {(source === 'none' || source === 'pending') && fullGame?.state === 'none' && (
                <button className="action" title="~500 MB and a real-time render on the render box — for games worth studying start to finish"
                  onClick={() => api.requestFullGame(matchId).then(onFullGameChange)}>Render full game</button>
              )}
              {source === 'none' && fullGame?.state === 'failed' && (
                <button className="action" onClick={() => api.retryRender(matchId, 'full').then(() => api.fullGameStatus(matchId).then(onFullGameChange))}>Retry render</button>
              )}
            </div>
          </div>
        )}
      </div>
    </div>
  )
}
