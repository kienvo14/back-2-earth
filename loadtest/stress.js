// Back2Earth stress test: how much traffic can the server side take before it breaks?
//
// players.js paces players the way the game does, so its request rate is fixed and it
// can't show capacity. This script instead raises the arrival rate in steps (an open
// model: new requests arrive on schedule whether or not earlier ones finished, the
// way real players keep clicking) and measures each step:
//   - achieved rate: how many of the scheduled iterations actually ran
//   - p50 / p95 latency, failed requests
// A setup "sustains" a step if p95 stays under P95_MS, under 1% fail, and at least 95%
// of the scheduled iterations ran (tools/stress_report.py applies this).
//
// Each iteration is one player action in the game's mix (see ACTIONS), from a pool of
// 50,000 player IPs, so per-player rate limits never trigger: this measures throughput,
// not 429s. Mock AI mode, so the AI calls cost nothing and take no time.
//
//   docker compose --profile loadtest run --rm k6 run /scripts/stress.js   (tools/loadtest.sh TEST=stress)
//   STEPS=100,500,1000 STEP_S=30 ...                                       (overrides)
import http from 'k6/http';
import { check } from 'k6';
import { Counter } from 'k6/metrics';

const BASE = __ENV.BASE_URL || 'http://127.0.0.1:8787';
const RESULTS = __ENV.RESULTS_DIR || '/scripts/results';
const STEPS = (__ENV.STEPS || '100,200,400,600,800,1000,1300,1600,2000').split(',').map((s) => parseInt(s, 10));
const STEP_S = parseInt(__ENV.STEP_S || '30', 10); // per step: RAMP_S to reach the rate, then hold
const RAMP_S = 5;
const TIMEOUT = __ENV.REQUEST_TIMEOUT || '5s';
const POOL = 50000;

// What a player does, weighted like players.js (per 10 s per player: 10 leaderboard
// reads, ~1.7 ECHO lines, ~1.4 crew chats, 1 run started and reported).
const ACTIONS = [
  ['leaderboard', 67],
  ['companion', 11],
  ['npc_talk', 5],
  ['escape_talk', 5],
  ['run', 12], // run_start then run_end: two requests
];
const TOTAL_WEIGHT = ACTIONS.reduce((sum, [, w]) => sum + w, 0);

// One completed iteration per step (scheduled ones that never ran show up as missing).
const completed = new Counter('completed_iterations');

const stages = STEPS.flatMap((rate) => [
  { target: rate, duration: `${RAMP_S}s` },
  { target: rate, duration: `${STEP_S - RAMP_S}s` },
]);

export const options = {
  discardResponseBodies: false,
  scenarios: {
    stress: {
      executor: 'ramping-arrival-rate',
      startRate: STEPS[0],
      timeUnit: '1s',
      preAllocatedVUs: 200,
      maxVUs: parseInt(__ENV.MAX_VUS || '3000', 10),
      stages,
    },
  },
  // Always-true thresholds: they never fail the run (breaking is the point), they only
  // make k6 report each step separately.
  thresholds: Object.fromEntries(STEPS.flatMap((rate) => [
    [`http_req_duration{step:${rate}}`, ['p(95)>=0']],
    [`http_req_failed{step:${rate}}`, ['rate<=1']],
    [`http_reqs{step:${rate}}`, ['count>=0']],
    [`completed_iterations{step:${rate}}`, ['count>=0']],
  ])),
};

export function setup() {
  return { start: Date.now() };
}

// The step being held right now, or 'ramp' while moving between steps.
function stepAt(start) {
  const elapsed = (Date.now() - start) / 1000;
  const index = Math.floor(elapsed / STEP_S);
  if (index >= STEPS.length || elapsed - index * STEP_S < RAMP_S) return 'ramp';
  return String(STEPS[index]);
}

function pick() {
  let roll = Math.random() * TOTAL_WEIGHT;
  for (const [name, weight] of ACTIONS) {
    roll -= weight;
    if (roll < 0) return name;
  }
  return ACTIONS[0][0];
}

const JSON_HEADERS = { 'Content-Type': 'application/json' };

export default function (data) {
  const step = stepAt(data.start);
  const n = Math.floor(Math.random() * POOL) + 1;
  const ip = `10.${(n >> 16) & 255}.${(n >> 8) & 255}.${n & 255}`;
  const params = (name) => ({ headers: Object.assign({ 'CF-Connecting-IP': ip }, JSON_HEADERS), tags: { name, step }, timeout: TIMEOUT });
  const post = (path, body, name) => http.post(`${BASE}${path}`, JSON.stringify(body), params(name));

  switch (pick()) {
    case 'leaderboard': {
      const r = http.get(`${BASE}/leaderboard?limit=10`, params('leaderboard'));
      check(r, { 'leaderboard 200': (x) => x.status === 200 });
      break;
    }
    case 'companion': {
      const r = post('/companion', {
        run_id: n, state_version: 1, event_id: 'help#1', room_id: 'cargo', objective_id: 'open_compartment',
        time_band: 'ok', inventory: [], recent_event: 'help', boots_use_count: 0, canonical_hint: 'Use the terminal.',
      }, 'companion');
      check(r, { 'companion 200': (x) => x.status === 200 });
      break;
    }
    case 'npc_talk': {
      const r = post('/npc/talk', {
        npc_id: 'crewmate', run_id: n, message: 'what should I do?', history: [],
        objective_id: 'start_evacuation', canonical_hint: 'Use the cockpit terminal (E).', room_id: 'cockpit', time_band: 'ok',
      }, 'npc_talk');
      check(r, { 'npc talk 200': (x) => x.status === 200 });
      break;
    }
    case 'escape_talk': {
      const r = post('/escape/talk', {
        npc_id: 'mara', state_version: 1, message: 'Can you lift the locker?', objective: 'Help Dhan.', flags: {},
        history: [], memory_notes: [], available_actions: { none: 'Answer', lift_locker: 'Lift the locker' },
      }, 'escape_talk');
      check(r, { 'escape talk 200': (x) => x.status === 200 });
      break;
    }
    default: { // a run: start it, then report it lost with 20 events (writes the run and events to Postgres)
      const start = post('/runs/start', { suit: 'mint', client: 'web', guest_id: `k6stress${n}` }, 'run_start');
      check(start, { 'run start 200': (x) => x.status === 200 });
      if (start.status === 200) {
        const events = Array.from({ length: 20 }, (_, i) => ({ t: i * 0.25, event: 'enter_room', room: 'engineering', objective: 'open_compartment' }));
        const end = post('/runs/end', { run_token: start.json('run_token'), outcome: 'lost', time_left_s: 30, events }, 'run_end');
        check(end, { 'run end 200': (x) => x.status === 200 });
      }
    }
  }
  completed.add(1, { step });
}

export function handleSummary(data) {
  const m = data.metrics;
  const lines = ['', `Back2Earth stress test: steps ${STEPS.join(', ')} iterations/s, ${STEP_S}s each`];
  for (const rate of STEPS) {
    const done = m[`completed_iterations{step:${rate}}`];
    const dur = m[`http_req_duration{step:${rate}}`];
    const failed = m[`http_req_failed{step:${rate}}`];
    if (!done || !dur) continue;
    const achieved = done.values.count / (STEP_S - RAMP_S);
    lines.push(`  ${String(rate).padStart(5)}/s  ran ${achieved.toFixed(0).padStart(5)}/s  p50 ${dur.values.med.toFixed(1)} ms  ` +
      `p95 ${dur.values['p(95)'].toFixed(1)} ms  failed ${(failed.values.rate * 100).toFixed(2)}%`);
  }
  lines.push('');
  return {
    stdout: lines.join('\n'),
    [`${RESULTS}/summary.json`]: JSON.stringify(data, null, 2),
  };
}
