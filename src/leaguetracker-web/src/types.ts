export interface RankInfo {
  queue: string
  tier: string
  division: string
  lp: number
  wins: number
  losses: number
  rankValue: number
  label: string
  asOfUtc: string
}

export interface JobStatus {
  jobName: string | null
  running: boolean
  processed: number
  total: number
  message: string
  startedUtc: string | null
}

export interface Status {
  riotId: string
  account: { id: string; owned: boolean; mediaPublic: boolean }
  /// null = not the owner's business (visitors never learn the key state)
  apiKeyConfigured: boolean | null
  matches: number
  rankedMatches: number
  deaths: number
  lpSnapshots: number
  replays: number
  patches: string[]
  dateFrom: string | null
  dateTo: string | null
  hideLp: boolean
  ranks: RankInfo[]
  job: JobStatus | null
  agents: AgentInfo[]
}

export interface AgentInfo {
  id: string
  agent: string
  version: string
  role: string
  paused: boolean
  state: string
  detail: string | null
  lastRecordingUtc: string | null
  youTubeReady: boolean
  lastError: string | null
  machine: string | null
  user: string | null
  owner: string | null
  mine: boolean
  seenUtc: string
  online: boolean
}

export interface AgentLog { file: string; whenUtc: string; sizeBytes: number }
/// A key the caller does not own (a renderer shared with everyone) arrives
/// with the first line only - no address, owner, heartbeat or logs.
export interface AgentKey {
  id: string; name: string; status: 'pending' | 'approved' | 'revoked'; role: 'recorder' | 'renderer'; online: boolean
  machine?: string
  ownerUserId?: string | null; ownerEmail?: string | null; bound?: boolean; mine?: boolean
  /// Accounts beyond the owner's this machine may also act for (shared-PC
  /// grants): ids for the assign form, Riot ids for display.
  actsFor?: string[]; actsForRiotIds?: string[]
  createdUtc?: string; decidedUtc?: string | null; lastSeenUtc?: string | null; lastIp?: string | null; note?: string | null
  /// The heartbeat of the agent running under this key, if it has reported.
  live?: AgentInfo | null
  logs?: AgentLog[]
}
export interface ClaimInfo { id: string; accountId: string; riotId: string; iconId: number; expiresUtc: string; attemptsLeft: number; state: 'pending' | 'verified' | 'expired' | 'failed' }
export interface JoinCodeInfo { code: string; role: 'recorder' | 'renderer'; expiresUtc: string }
export interface MyAgents { latestVersion: string | null; keys: AgentKey[]; joinCodes: JoinCodeInfo[] }
export interface AdminUser {
  id: string; email: string; displayName: string; isAdmin: boolean; createdUtc: string; lastSeenUtc: string | null
  invitedUtc: string | null; inviteSentUtc: string | null
  /// Added by an admin and not signed in yet: re-invitable, removable.
  invited: boolean
  providerLinked: boolean
  logins: string[]; accounts: string[]; agents: number
}
export interface AdminUsers { invitesConfigured: boolean; users: AdminUser[] }
export interface InviteResult { user: AdminUser; mailed: boolean; warning: string | null }
export interface BuildVersion { version: string | null; builtUtc: string | null; startedUtc: string; environmentName: string }

export interface MatchSummary {
  id: string
  queueId: number
  queueName: string
  isRanked: boolean
  gameMode: string
  patch: string
  date: string
  gameEndUtc: string
  durationMin: number
  champion: string
  position: string
  win: boolean
  kills: number
  deaths: number
  assists: number
  kda: string
  cs: number
  gold: number
  damageToChampions: number
  visionScore: number
  champLevel: number
  hasTimeline: boolean
  avgAllyRank: string | null
  avgEnemyRank: string | null
  rankGapLp: number | null
  allyRanksKnown: number
  enemyRanksKnown: number
  ranksAtGameTime: boolean
  lpChange: number | null
  lpBefore: string | null
  lpAfter: string | null
  timeInEnemyHalfPct: number | null
  avgNearestAllyDist: number | null
  skillshotsHit: number | null
  skillshotsDodged: number | null
  opponentChampion: string | null
  enemyJungler: string | null
  allyJungler: string | null
  isRemake: boolean
  /** Remake Riot still booked as a result (its W/L counter moved) - counts as a game. */
  remakeCounted?: boolean
  csAt10: number | null
  laneGoldDiff10: number | null
  killParticipation: number | null
  soloKills: number
  items: string | null
  summoner1Id: number | null
  summoner2Id: number | null
  hasReplay: boolean
  myCompanion: string | null
  enemyCompanion: string | null
  companionRole: string | null
}

export interface MatchPage {
  total: number
  items: MatchSummary[]
}

export interface ChampionFacet { name: string; count: number }

export interface MatchFacets {
  champions: ChampionFacet[]
  opponents: ChampionFacet[]
  patches: string[]
}

export interface MatchFilters {
  queue?: string
  role?: string
  champion?: string
  opponent?: string
  patch?: string
}

export interface Participant {
  participantId: number
  riotId: string
  champion: string
  position: string
  teamId: number
  isMe: boolean
  isAlly: boolean
  win: boolean
  kills: number
  deaths: number
  assists: number
  cs: number
  gold: number
  damageToChampions: number
  visionScore: number
  champLevel: number
  tier: string | null
  division: string | null
  lp: number | null
  seasonWins: number | null
  seasonLosses: number | null
  rankValue: number | null
  rankQueue: string | null
  rankLabel: string | null
  winratePct: number | null
  summoner1Id: number
  summoner2Id: number
  primaryStyleId: number
  subStyleId: number
  keystoneId: number
  items: string
  skillshotsHit: number | null
  skillshotsDodged: number | null
  skillshotDodgesLateWindow: number | null
  killParticipation: number | null
  perksJson: string
  pingsJson: string
  spell1Casts: number
  spell2Casts: number
  spell3Casts: number
  spell4Casts: number
  summoner1Casts: number
  summoner2Casts: number
}

export interface Perks {
  styles: Array<{
    description: string
    style: number
    selections: Array<{ perk: number }>
  }>
  statPerks: { offense: number; flex: number; defense: number }
}

export interface LaneDiffCheckpoint {
  min: number
  gold: number
  xp: number
  cs: number
  level: number
  myCs: number
  myLevel: number
  oppCs: number
  oppLevel: number
  myItems: number[]
  oppItems: number[]
  myKills: number
  myDeaths: number
  oppKills: number
  oppDeaths: number
}

export interface TeamObjectiveCounts {
  towers: number
  inhibitors: number
  dragons: number
  barons: number
  heralds: number
  grubs: number
  atakhan: number
}

export interface KillMoment {
  timeSec: number
  gameTime: string
  victim: string | null
}

export interface DeathEvent {
  timeSec: number
  gameTime: string
  x: number
  y: number
  killedBy: string
  assistedBy: string
  damageFrom: string
  enemiesOnYou: number
  bounty: number
  shutdown: number
  myLevel: number | null
  myTotalGold: number | null
  myCs: number | null
  enemiesNearDeath: number | null
  alliesNearDeath: number | null
  nearestAllyDist: number | null
  totalDamageReceived: number | null
  damageInstanceCount: number | null
  topSource: string | null
  topSourceShare: number | null
  secondsAfterObjective: number | null
  objectiveBefore: string | null
  zone: string
  followTeammate: string | null
  followTeammateRole: string | null
  followTeammateCaughtBy: string | null
  followSecondsAfter: number | null
  followDistance: number | null
  followAlliesDownBefore: number | null
  followPureLoss: boolean | null
  followTeamGoldDiff: number | null
  damageInstances: DamageInstance[]
}

export interface DamageInstance {
  source: string
  spellName: string
  physical: number
  magic: number
  trueDamage: number
  total: number
}

export interface ObjectiveEventDto {
  timeSec: number
  gameTime: string
  kind: string
  subKind: string
  byMyTeam: boolean
  killer: string | null
}

export interface MatchMacro {
  avgUnspentGold: number | null
  maxUnspentGold: number | null
  firstWardSec: number | null
  firstControlWardSec: number | null
  wardsFirst10: number
  level6LeadSec: number | null
  level11LeadSec: number | null
  level16LeadSec: number | null
  friendlyEpicObjectives: number
  objectivesPresentFor: number
}

export interface MatchDetail {
  summary: MatchSummary
  ranksAtGameTime: boolean
  macro: MatchMacro
  mySide: string
  teamObjectives: { ally: TeamObjectiveCounts; enemy: TeamObjectiveCounts }
  skillOrder: number[]
  /** Ahri only: E casts and enemy champions immobilised (Riot's counter). */
  charm: { casts: number; landed: number } | null
  laning: {
    csAt10: number | null
    csAt15: number | null
    laneGoldDiff10: number | null
    laneXpDiff10: number | null
    laneCsDiff10: number | null
    laneGoldDiff15: number | null
    laneXpDiff15: number | null
    laneCsDiff15: number | null
    firstToLevel2: boolean | null
    checkpoints: LaneDiffCheckpoint[] | null
  }
  wards: { wardsPlaced: number; wardsKilled: number; controlWards: number }
  participants: Participant[]
  deaths: DeathEvent[]
  kills: KillMoment[]
  fights: FightCluster[] | null
  objectives: ObjectiveEventDto[]
  itemEvents: { timeSec: number; kind: string; itemId: number }[]
}

/** The analyzer's fight clusters - either team's, whether or not I was in
 *  them - as persisted per match (camelCase FightsJson pass-through). */
export interface FightCluster {
  startSec: number
  endSec: number
  kind: 'duel' | 'skirmish' | 'teamfight'
  result: 'won' | 'lost' | 'draw'
  participated: boolean
  allies: number
  enemies: number
  allyKills: number
  enemyKills: number
  goldSwing: number
  convertedObjective: boolean
}

export interface AnalyticsSummary {
  games: number
  totalDeaths: number
  deathsPerGame: number
  collapseDeaths: number
  isolatedDeaths: number
  postObjectiveDeaths: number
  burstDeaths: number
  avgEnemiesNearDeath: number | null
  avgNearestAllyDistAtDeath: number | null
  avgTimeInEnemyHalfPct: number
  avgNearestAllyDistOverall: number
  avgSkillshotsHit: number
  avgSkillshotsDodged: number
}

export interface LpPoint {
  timestampUtc: string
  queue: string
  tier: string
  division: string
  lp: number
  wins: number
  losses: number
  rankValue: number
  label: string
}

export interface CountedItem {
  key: string
  count: number
  share: number
}

export interface BucketStat {
  games: number
  wins: number
  winRate: number
}

export interface LaneStateStats {
  ahead: BucketStat
  even: BucketStat
  behind: BucketStat
  at15: { ahead: BucketStat; even: BucketStat; behind: BucketStat }
  trajectory: {
    leadsHeldAt20: { held: number; of: number }
    deficitsRecoveredAt20: { recovered: number; of: number }
    leadsAt20Won: { won: number; of: number }
  }
}

export interface ProfileMetric {
  key: string
  label: string
  category: string
  unit: string
  higherIsBetter: boolean
  description: string
  avg: number
  avgWins: number | null
  avgLosses: number | null
  separationPct: number | null
  games: number
  recent: number[]
}

export interface ProfileGroup {
  games: number
  wins: number
  metrics: ProfileMetric[]
}

export interface ChallengeRow {
  id: number
  name: string
  description: string
  level: string
  levelRank: number
  percentile: number | null
  value: number | null
  levelShare: number | null
  nextLevel: string | null
  nextLevelShare: number | null
}

export interface ChallengeBenchmark {
  asOfUtc: string | null
  challenges: ChallengeRow[]
}

export interface ClipEvent {
  kind: 'kill' | 'death'
  timeSec: number
}

/** A jump point on the VOD review card. Fights carry a label ("teamfight
 *  4v5 · lost") and a tone so the marker can say more than kill/death. */
export interface VodMoment {
  kind: 'kill' | 'death' | 'fight'
  timeSec: number
  label?: string
  tone?: 'win' | 'loss' | 'neutral'
}

/** A window the map replay can open: a fight spans its cluster, everything
 *  else is one instant. withoutMe marks the fights the player's own footage
 *  never saw - the map's reason to exist. */
export interface MapMoment {
  kind: 'fight' | 'kill' | 'death' | 'objective' | 'ult'
  timeSec: number
  endSec?: number
  label: string
  tone?: 'win' | 'loss' | 'neutral'
  withoutMe?: boolean
}

export interface TrackParticipant { pid: number; champion: string; teamId: number; isMe: boolean; isAlly: boolean; position: string }
/** p is indexed by participant id - 1; null where the frame had no sample. */
export interface TrackFrame { t: number; p: ([number, number] | null)[] }
export interface TrackKill { t: number; killer: number; victim: number; assists: number[]; damage: number[]; x: number; y: number }
export interface TrackObjective { t: number; kind: string; subKind: string; byMyTeam: boolean; killer: number; x: number; y: number }
export interface MatchTrack {
  matchId: string
  durationSec: number
  myPid: number
  participants: TrackParticipant[]
  frames: TrackFrame[]
  kills: TrackKill[]
  objectives: TrackObjective[]
}

export interface ClipInfo {
  index: number
  label: string
  startSec: number
  endSec: number
  events: ClipEvent[]
  /** "moment" = my kills/deaths (camera on me); "fight" = a team fight I
   *  was not in, filmed from cameraChampion's POV. */
  kind: 'moment' | 'fight'
  cameraChampion: string | null
  url: string
  ready: boolean
}

export interface RenderQueueRow {
  matchId: string
  champion: string
  gameEndUtc: string
  kind: 'clips' | 'full' | 'highlights'
  status: 'pending' | 'partial' | 'rendering' | 'done' | 'failed' | 'no-events'
  error: string | null
  gaps: string | null
}

export interface FullGameStatus {
  playbackUrl?: string
  state: 'none' | 'requested' | 'rendering' | 'done' | 'failed'
  keep: boolean
  sizeMb: number | null
  renderedUtc: string | null
  error: string | null
}

/** The post-game review filmed from the replay, one mp4 per game. */
export interface HighlightsStatus {
  state: 'none' | 'pending' | 'rendering' | 'done' | 'failed' | 'expired'
  keep: boolean
  sizeMb: number | null
  renderedUtc: string | null
  error: string | null
  /** The replay is still here and nothing is queued: an owner may ask. */
  canRequest: boolean
}

export interface VodClockPair {
  videoSec: number
  gameSec: number
}

export interface VodSegment {
  startUtc: string
  videoOffsetSec: number
  videoSec: number
}

export interface VodMeta {
  matchId: string | null
  gameMode: string | null
  activePlayer: string | null
  recordingStartUtc: string
  recordingEndUtc: string
  width: number
  height: number
  fps: number
  encoder: string
  clockMap: VodClockPair[]
  // Absent on sidecars from before segmented recording.
  segments?: VodSegment[]
}

/** One use of the ult on the video's clock. confirmed = the recorder saw
 *  the R slot go on cooldown; otherwise it is a chain of R presses. */
export interface VodUlt { videoSec: number; presses: number; confirmed: boolean }

export interface VodApm {
  bucketSec: number
  apm: number[]
  averageApm: number
  // Absent from series computed before ult tracking.
  ults?: VodUlt[]
  ultSource?: 'hud' | 'keys' | null
}

export interface VodStatus {
  playbackUrl?: string
  posterUrl?: string
  local?: boolean
  exists: boolean
  sizeMb: number | null
  youtubeUrl: string | null
  meta: VodMeta | null
  apm: VodApm | null
}

/** One stop of the post-game review, in game-clock seconds. */
export interface ReelMoment {
  kind: 'fight' | 'kill' | 'death'
  timeSec: number
  startSec: number
  endSec: number
  title: string
  detail: string
}

export interface StorageInfo {
  rawGamesMb: number
  replaysMb: number
  clipsMb: number
  fullGamesMb: number
  highlightsMb: number
  vodsMb: number
  databaseMb: number
  keptClipsMb: number
  mediaGb: number
  allowanceGb: number
  keptAllowanceGb: number
  diskFreeGb: number
  diskFloorGb: number
  currentPatch: string | null
  clipPatches: number
  replayPatches: number
}

export interface ClipsStatus {
  kept: boolean
  expiry: { reason: 'patch' | 'pressure' | string; patch: string | null; atUtc: string; clips: number; bytes: number } | null
  clipPatches: number
}

export interface LensTile {
  key: string
  label: string
  desc: string
  unit: string
  decimals: number
  /** null = context-dependent: displayed but never scored or judged. */
  higherIsBetter: boolean | null
  value: number | null
  old: number | null
  series: (number | null)[]
}

export interface LensSub {
  key: string
  label: string
  desc: string
  score: number | null
  tiles: LensTile[]
}

export interface LensCategory {
  key: string
  label: string
  score: number | null
  subs: LensSub[] | null
  tiles: LensTile[] | null
}

export interface LensResponse {
  games: number
  window: number
  hasBaseline: boolean
  winrate: number
  recentWins: boolean[]
  topChampion: string | null
  topChampionOld: string | null
  categories: LensCategory[]
}

export type ReviewVerdict = 'yes' | 'mixed' | 'no' | null

/** The fifth verdict, folded from the four questions - describes the contest, never the game. */
export type ContestVerdict = 'dominated' | 'won' | 'split' | 'lost' | 'runover' | null

export interface ReviewComponent { label: string; delta: number }
/** One consequential absence; where/paid describe the ABSENT laner. */
export interface LedgerMoment { timeSec: number; kills: number; where: string; distance: number | null; paid: boolean }
export interface ConcededEpic { kind: string; timeSec: number; myDistance: number; alliesNear: number; paid: boolean }

export interface MatchReview {
  matchId: string
  contest: ContestVerdict
  laneDuel: {
    verdict: ReviewVerdict
    detail: {
      opponent: string
      laneGoldDiff10: number | null
      laneGoldDiff15: number | null
      lateGold: { min: number; gold: number } | null
      killsOnOpponent: number
      deathsToOpponent: number
      theirCashKills: number
      myCashKills: number
      theirCashIns: LedgerMoment[]
      myCashIns: LedgerMoment[]
      components: ReviewComponent[]
    }
  } | null
  fights: {
    verdict: ReviewVerdict
    detail: {
      participated: number
      won: number
      lost: number
      draw: number
      converted: number
      conceded: number
      overstays: { timeSec: number; alliesNear: number; enemiesNear: number; killedBy: string }[]
      paidAbsences: { startSec: number; result: string; size: string; paid: string[] }[]
    }
  }
  discipline: {
    verdict: ReviewVerdict
    detail: {
      deaths: number
      ganked: number
      followIns: number
      followInsTraded: number
      fogPicks: number
      outnumbered: number
      outnumberedTraded: number
      withTeam: number
      flagged: number
      fightsStepped: number
      concededEpicsAbsent: ConcededEpic[]
    }
  }
  stewardship: {
    verdict: ReviewVerdict
    detail: {
      startMin: number
      startGold: number
      endMin: number
      endGold: number
      state: string
      summary: string
      teamGold15: number | null
      teamGold20: number | null
    }
  } | null
}

export type ReviewVerdicts = Record<string, {
  contest: ContestVerdict
  laneDuel: ReviewVerdict
  fights: ReviewVerdict
  discipline: ReviewVerdict
  stewardship: ReviewVerdict
}>

export interface FundamentalArea {
  key: string
  label: string
  tier: string
  desc: string
  measured: string
  score: number | null
  tiles: LensTile[]
  ladder: {
    level: string
    levelRank: number
    topShare: number | null
    challenges: ChallengeRow[]
  } | null
}

export interface FundamentalsResponse {
  games: number
  window: number
  hasBaseline: boolean
  winrate: number
  challengesAsOfUtc: string | null
  areas: FundamentalArea[]
}

export interface LiveParticipant {
  championId: number
  teamId: number
  riotId: string | null
  isMe: boolean
}

export interface LiveGame {
  matchId: string
  queueId: number
  queue: string
  startedUtc: string | null
  /** Where the in-game clock reads 0:00 (spectator's start, calibrated server-side). */
  clockStartUtc: string | null
  detectedUtc: string
  myChampionId: number
  myTeamId: number
  avgAllyRank: string | null
  avgEnemyRank: string | null
  rankGapLp: number | null
  participants: LiveParticipant[]
}

export interface MatchupRow {
  opponent: string
  games: number
  wins: number
  winRate: number
  avgKills: number
  avgDeaths: number
  avgAssists: number
  kp: number
  laneGoldAt10: number | null
  kda: number
  avgGameSec: number
}

export interface SplitRow {
  key: string
  games: number
  wins: number
  winRate: number
  kda: number
  avgKills: number
  avgDeaths: number
  avgAssists: number
  kp: number
  csPerMin: number
  dpm: number
  laneGoldAt10: number | null
  deathsPerGame: number
  /** Oldest first, so form dots read left-to-right like the profile header. */
  last5: boolean[]
  lpTotal: number | null
  lpKnown: number
  detail: {
    csAt10: number
    soloKillsPerGame: number
    visionPerMin: number
    skillshotsDodgedPerGame: number
    avgGameSec: number
    totalGameSec: number
    triples: number
    quadras: number
    pentas: number
    side: { blue: BucketStat; red: BucketStat }
    matchups: MatchupRow[]
  } | null
}

export interface SeriesPoint {
  id: string
  date: string
  win: boolean
  n: number
  rollingWinRate10: number
  laneGoldAt10: number | null
  csAt10: number | null
}

export interface Stats {
  scope: {
    games: number
    wins: number
    losses: number
    winRate: number
    dateFrom: string | null
    dateTo: string | null
    champions: number
    /** Set on the season window when a split reset was seen: games after it only. */
    seasonStartUtc?: string | null
  }
  overall: {
    kda: number
    avgKills: number
    avgDeaths: number
    avgAssists: number
    kp: number
    dpm: number
    gpm: number
    csPerMin: number
    csAt10: number
    laneGoldAt10: number | null
    laneCsAt10: number | null
    laneGoldAt10ByRole: { role: string; avg: number }[]
    visionPerMin: number
    controlWardsPerGame: number
    deathsPerGame: number
    deathsPre10: number
    deaths10To20: number
    deathsPost20: number
    soloKillsPerGame: number
    dpmEarly: number
    dpmMid: number
    dpmLate: number
    damageTakenPerMin: number
    triples: number
    quadras: number
    pentas: number
    skillshotsHitPerGame: number
    skillshotsDodgedPerGame: number
  }
  winrateByLaneState: LaneStateStats
  deathZones: CountedItem[]
  topKillers: CountedItem[]
  followIn: {
    totalDeaths: number
    followIns: number
    rate: number
    pureLoss: number
    twoPlusDown: number
    byRole: CountedItem[]
    goldState: { behind: number; even: number; ahead: number }
  }
  profile: {
    all: ProfileGroup
    evenBehind: ProfileGroup
    ahead: ProfileGroup
  }
  byChampion: SplitRow[]
  byRole: SplitRow[]
  series: SeriesPoint[]
  lpDeltas: { queue: string; last7: number | null; last30: number | null }[]
  observations: string[]
}

export interface LpPerGame {
  id: string
  gameEndUtc: string
  queueName: string
  champion: string
  position: string
  win: boolean
  kda: string
  lpBefore: string | null
  lpAfter: string | null
  lpChange: number | null
}

export interface StopLoss {
  streak: number
  lastGameEndUtc: string | null
  minutesSinceLastGame: number | null
  sessionActive: boolean
  nextGame: Array<{ afterLosses: number; games: number; winRate: number | null }>
}

// --- Gameplans: per-champion reference points and how each game met them ---

export type GameplanPhase = 'early' | 'mid' | 'late'
/** na = the game gave no opportunity; pending = the row predates LevelSecs (a reprocess fills it). */
export type PointStatus = 'met' | 'missed' | 'na' | 'pending'

export interface RuleSpec { kind: string; params: Record<string, number> }

export interface ReferencePoint {
  id: string
  phase: GameplanPhase
  text: string
  rule: RuleSpec
}

export interface Gameplan {
  champion: string
  points: ReferencePoint[]
  updatedUtc: string
}

export interface GameplanSummary { champion: string; points: number; updatedUtc: string }

export interface GameplanImportResult { champion: string; points: number; error: string | null }

export interface PointEvaluation {
  id: string
  phase: GameplanPhase
  text: string
  rule: RuleSpec
  result: { status: PointStatus; detail: string }
}

export interface MatchGameplan {
  matchId: string
  champion: string
  hasPlan: boolean
  points: PointEvaluation[]
  summary: Partial<Record<PointStatus, number>>
}

export interface GameplanAdherence {
  champion: string
  games: Array<{ id: string; win: boolean; gameEndUtc: string; summary: Partial<Record<PointStatus, number>> }>
  points: Array<ReferencePoint & {
    met: number; missed: number; na: number; pending: number
    /** Wins among the met / missed games - "does this point travel with winning?", context not verdict. */
    winsWhenMet: number; winsWhenMissed: number
    recent: Array<{ matchId: string; status: PointStatus }>
  }>
}
