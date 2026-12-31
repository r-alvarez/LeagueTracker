import { useState } from 'react'
import { account } from '../account'
import { api } from '../api'
import type { HighlightsStatus } from '../types'

// The post-game review as a video: Riot's replay with the camera on the
// player, cut to the key moments by the render box. Collapsed to a line until
// asked for, so it can lead the page without pushing the footage off it.
export default function HighlightsCard({ matchId, fileName, status, onChange, canManage }: {
  matchId: string
  fileName: string
  status: HighlightsStatus | null
  onChange: (s: HighlightsStatus) => void
  canManage: boolean
}) {
  const [open, setOpen] = useState(false)
  const [error, setError] = useState<string | null>(null)
  if (!status) return null
  const mayRequest = canManage && status.canRequest
  if (status.state === 'none' && !mayRequest) return null

  const run = (action: Promise<HighlightsStatus>) => {
    setError(null)
    action.then(onChange).catch(e => setError(String(e.message ?? e)))
  }
  // A re-render replaces the file under the same address.
  const url = account.apiUrl(`/api/matches/${matchId}/highlights`) + `?v=${encodeURIComponent(status.renderedUtc ?? '')}`

  return (
    <div className="card highlights-card">
      <div className="highlights">
        <h2>Highlights</h2>
        <div className="highlights-now mut">
          {status.state === 'done' && <span>your fights, kills and deaths from the replay · {Math.round(status.sizeMb ?? 0)} MB{status.keep && ' · kept'}</span>}
          {status.state === 'pending' && <span>Waiting for the render box to film them from the replay.</span>}
          {status.state === 'rendering' && <span>The render box is filming them now.</span>}
          {status.state === 'expired' && <span>The video was removed to save space{status.canRequest ? '.' : ', and the replay is gone too.'}</span>}
          {status.state === 'failed' && <span><span className="loss">Couldn’t be made:</span> {status.error}</span>}
          {status.state === 'none' && <span>Not made for this game yet.</span>}
        </div>
        <div className="highlights-controls">
          {status.state === 'done' && (
            <>
              <button type="button" className="action primary" aria-expanded={open} onClick={() => setOpen(o => !o)}>{open ? 'Close' : '▶ Watch highlights'}</button>
              <a className="action" href={url} download={fileName}>Download</a>
              {canManage && (
                <>
                  <button type="button" className="action" title={status.keep ? 'Let it be removed with the others' : 'Never remove this one automatically'}
                    onClick={() => run(api.toggleHighlightsKeep(matchId))}>{status.keep ? 'unkeep' : 'keep'}</button>
                  <button type="button" className="action" onClick={() => {
                    if (window.confirm('Delete these highlights? Once the game’s patch has passed they can’t be made again.')) { setOpen(false); run(api.deleteHighlights(matchId)) }
                  }}>delete</button>
                </>
              )}
            </>
          )}
          {mayRequest && <button type="button" className="action" onClick={() => run(api.requestHighlights(matchId))}>{status.state === 'failed' ? 'Try again' : 'Make highlights'}</button>}
        </div>
      </div>
      {error && <p className="loss sm-text" role="alert">{error}</p>}
      {open && status.state === 'done' && <video className="footage-video" src={url} controls autoPlay />}
    </div>
  )
}
