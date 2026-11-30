// Back2Earth load test: PLAYERS simulated players hitting the full stack through
// the load balancer (compose.yaml). Each player has their own IP, sent as
// CF-Connecting-IP as Cloudflare would, so sticky routing and per-player rate
// limits behave as in production, and paces requests the way the game does.
//
// The backends run in mock AI mode, so this measures our stack (balancer,
// backends, Redis, Postgres), not Gemini or ElevenLabs latency.
//
//   docker compose --profile loadtest run --rm k6          (tools/loadtest.sh wraps it)
//   PLAYERS=500 DURATION=2m P95_MS=400 ...                 (overrides)
import http from 'k6/http';
import { check, sleep } from 'k6';

const BASE = __ENV.BASE_URL || 'http://127.0.0.1:8787';
const PLAYERS = parseInt(__ENV.PLAYERS || '200', 10);
const DURATION = __ENV.DURATION || '90s';
const P95_MS = parseInt(__ENV.P95_MS || '300', 10);
const RESULTS = __ENV.RESULTS_DIR || '/scripts/results';
// The outage window, as wall-clock times (ms since epoch) that tools/loadtest.sh
// chose and acts on, so phases match the real events however long k6 took to
// start. The "outage" phase includes 10 s after the restart, while the backend
// rejoins. Without them (k6 run by hand), the window is counted from k6's start.
const RAMP_S = 15;
const DOWN_AT = parseInt(__ENV.DOWN_AT || '40', 10);
const DOWN_FOR = parseInt(__ENV.DOWN_FOR || '30', 10);
const OUTAGE_FROM = parseInt(__ENV.OUTAGE_FROM || '0', 10);
const OUTAGE_TO = parseInt(__ENV.OUTAGE_TO || '0', 10);
// The game gives up on slow calls (ECHO after 3 s); without this, k6 would wait
// 60 s on a dead backend and an outage would show up as missing requests, not errors.
const TIMEOUT = __ENV.REQUEST_TIMEOUT || '5s';
const PHASES = ['before', 'outage', 'after'];

const ENDPOINTS = ['leaderboard', 'companion', 'npc_talk', 'escape_talk', 'run_start', 'run_end'];

export const options = {
  scenarios: {
    players: {
      executor: 'ramping-vus',
      startVUs: 0,
      stages: [
        { duration: '15s', target: PLAYERS }, // players arrive
        { duration: DURATION, target: PLAYERS },
        { duration: '10s', target: 0 },       // and leave
      ],
      gracefulRampDown: '5s',
    },
  },
  thresholds: Object.assign(
    {
      http_req_failed: ['rate<0.01'],                 // under 1% errors, even through a backend failure
      http_req_duration: [`p(95)<${P95_MS}`],
      checks: ['rate>0.99'],
    },
    // Per-endpoint latency (also makes k6 report each one separately).
    Object.fromEntries(ENDPOINTS.map((n) => [`http_req_duration{name:${n}}`, [`p(95)<${P95_MS * 2}`]])),
    // Always-true thresholds, only so k6 reports errors and latency per phase.
    Object.fromEntries(PHASES.flatMap((p) => [
      [`http_req_failed{phase:${p}}`, ['rate<=1']],
      [`http_req_duration{phase:${p}}`, ['p(95)>=0']],
      [`http_reqs{phase:${p}}`, ['count>=0']],
    ])),
  ),
};

const JSON_HEADERS = { 'Content-Type': 'application/json' };

function player() {
  const vu = __VU;
  return {
    ip: `10.${(vu >> 16) & 255}.${(vu >> 8) & 255}.${vu & 255}`,
    guest: `k6player${vu}`, // matches the server's guest id rule: [a-z0-9]{8,32}
  };
}

function phaseAt(startMs) {
  const now = Date.now();
  const from = OUTAGE_FROM || startMs + (RAMP_S + DOWN_AT) * 1000;
  const to = (OUTAGE_TO || from + DOWN_FOR * 1000) + 10000;
  if (now < from) return 'before';
  return now < to ? 'outage' : 'after';
}

let phase = 'before';

function post(path, body, name, ip) {
  return http.post(`${BASE}${path}`, JSON.stringify(body), {
    headers: Object.assign({ 'CF-Connecting-IP': ip }, JSON_HEADERS),
    tags: { name, phase },
    timeout: TIMEOUT,
  });
}

let runToken = null; // per player (each VU has its own copy)

export function setup() {
  return { start: Date.now() };
}

export default function (data) {
  const { ip, guest } = player();
  const i = __ITER;
  phase = phaseAt(data.start);

  // Every second: the leaderboard (the menu and win screen poll it).
  const board = http.get(`${BASE}/leaderboard?limit=10`, { headers: { 'CF-Connecting-IP': ip }, tags: { name: 'leaderboard', phase }, timeout: TIMEOUT });
  check(board, { 'leaderboard 200': (r) => r.status === 200 });

  // Every 6 s: an ECHO line (bucket: 6 burst, 1 per 5 s).
  if (i % 6 === 0) {
    const r = post('/companion', {
      run_id: __VU, state_version: i, event_id: `help#${i}`, room_id: 'cargo', objective_id: 'open_compartment',
      time_band: 'ok', inventory: [], recent_event: 'help', boots_use_count: 0, canonical_hint: 'Use the terminal.',
    }, 'companion', ip);
    check(r, { 'companion 200': (x) => x.status === 200 });
  }

  // Crew chat, twice per 14 s across both chat routes (bucket: 5 burst, 1 per 6 s).
  if (i % 14 === 3) {
    const r = post('/npc/talk', {
      npc_id: 'crewmate', run_id: __VU, message: 'what should I do?', history: [],
      objective_id: 'start_evacuation', canonical_hint: 'Use the cockpit terminal (E).', room_id: 'cockpit', time_band: 'ok',
    }, 'npc_talk', ip);
    check(r, { 'npc talk 200': (x) => x.status === 200 });
  }
  if (i % 14 === 10) {
    const r = post('/escape/talk', {
      npc_id: 'mara', state_version: i, message: 'Can you lift the locker?', objective: 'Help Dhan.', flags: {},
      history: [], memory_notes: [], available_actions: { none: 'Answer', lift_locker: 'Lift the locker' },
    }, 'escape_talk', ip);
    check(r, { 'escape talk 200': (x) => x.status === 200 });
  }

  // A run every 10 s: start, then report it (writes the run and its events to Postgres).
  if (i % 10 === 0) {
    const r = post('/runs/start', { suit: 'mint', client: 'web', guest_id: guest }, 'run_start', ip);
    check(r, { 'run start 200': (x) => x.status === 200 });
    runToken = r.status === 200 ? r.json('run_token') : null;
  }
  if (i % 10 === 5 && runToken) {
    const events = Array.from({ length: 20 }, (_, n) => ({ t: n * 0.25, event: 'enter_room', room: 'engineering', objective: 'open_compartment' }));
    const r = post('/runs/end', { run_token: runToken, outcome: 'lost', time_left_s: 30, events }, 'run_end', ip);
    check(r, { 'run end 200': (x) => x.status === 200 });
    runToken = null;
  }

  sleep(1);
}

// A short report for people (stdout) and the full numbers for tools/loadtest_report.py.
export function handleSummary(data) {
  const m = data.metrics;
  const ms = (v) => (v === undefined ? '-' : `${v.toFixed(1)} ms`);
  const lines = [
    '',
    `Back2Earth load test: ${PLAYERS} players`,
    `  requests      ${m.http_reqs.values.count} (${m.http_reqs.values.rate.toFixed(1)}/s)`,
    `  failed        ${(m.http_req_failed.values.rate * 100).toFixed(2)}%`,
    `  latency       p50 ${ms(m.http_req_duration.values.med)}  p95 ${ms(m.http_req_duration.values['p(95)'])}  max ${ms(m.http_req_duration.values.max)}`,
  ];
  for (const name of ENDPOINTS) {
    const sub = m[`http_req_duration{name:${name}}`];
    if (sub) lines.push(`  ${name.padEnd(13)} p95 ${ms(sub.values['p(95)'])}`);
  }
  for (const p of PHASES) {
    const failed = m[`http_req_failed{phase:${p}}`];
    const reqs = m[`http_reqs{phase:${p}}`];
    if (failed && reqs) lines.push(`  ${p.padEnd(13)} ${reqs.values.count} requests, ${(failed.values.rate * 100).toFixed(2)}% failed`);
  }
  lines.push('');
  return {
    stdout: lines.join('\n'),
    [`${RESULTS}/summary.json`]: JSON.stringify(data, null, 2),
  };
}
