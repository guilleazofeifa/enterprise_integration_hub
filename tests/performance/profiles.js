// Shared load profiles. Select with `-e PROFILE=smoke|load|stress|soak` (default: smoke).
// smoke:  1 user for 30 s: does the script and the target work at all?
// load:   the expected peak (ramp up, hold, ramp down): do we meet the targets?
// stress: past the expected peak: where does it bend, and does it recover?
// soak:   moderate load for a long time: leaks, token expiry, slow degradation.
const profiles = {
  smoke: { vus: 1, duration: '30s' },
  load: {
    stages: [
      { duration: '1m', target: 20 },
      { duration: '5m', target: 20 },
      { duration: '1m', target: 0 },
    ],
  },
  stress: {
    stages: [
      { duration: '2m', target: 20 },
      { duration: '2m', target: 60 },
      { duration: '2m', target: 120 },
      { duration: '2m', target: 0 },
    ],
  },
  soak: {
    stages: [
      { duration: '2m', target: 15 },
      { duration: '2h', target: 15 },
      { duration: '2m', target: 0 },
    ],
  },
};

export function profile() {
  const name = __ENV.PROFILE || 'smoke';
  if (!profiles[name]) {
    throw new Error(`Unknown PROFILE '${name}'. Use one of: ${Object.keys(profiles).join(', ')}`);
  }
  return profiles[name];
}
