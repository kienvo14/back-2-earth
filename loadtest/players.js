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

function post(path, body, name, ip) {
  return http.post(`${BASE}${path}`, JSON.stringify(body), {
    headers: Object.assign({ 'CF-Connecting-IP': ip }, JSON_HEADERS),
    tags: { name },
  });
}

let runToken = null; // per player (each VU has its own copy)

export default function () {
  const { ip, guest } = player();
  const i = __ITER;

  // Every second: the leaderboard (the menu and win screen poll it).
  const board = http.get(`${BASE}/leaderboard?limit=10`, { headers: { 'CF-Connecting-IP': ip }, tags: { name: 'leaderboard' } });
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
  lines.push('');
  return {
    stdout: lines.join('\n'),
    [`${RESULTS}/summary.json`]: JSON.stringify(data, null, 2),
  };
}
