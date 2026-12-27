const empty = status => new Response(null, {status});
const within = (v, a, b) => Number.isFinite(v) && v >= a && v <= b;
const sensor = (v, max) => v === null || within(v, 0, max);
const maxBodyBytes = 32 * 1024;

export function valid(p) {
  if (!p || Object.keys(p).sort().join() !== "id,part,rows,schema" ||
      p.schema !== 1 || typeof p.id !== "string" || !/^[a-f0-9]{32}$/.test(p.id) ||
      ![1,2].includes(p.part) || !Array.isArray(p.rows) ||
      !within(p.rows.length, 1, 240)) return false;
  const seen = new Set();
  return p.rows.every(row => {
    if (!Array.isArray(row) || row.length !== 9) return false;
    const [minute,chip,mode,temp,ambient,load,watts,other,rpm] = row;
    if (!(Number.isInteger(minute) && within(minute,0,43200) &&
      ["CPU","GPU"].includes(chip) && [0,1].includes(mode) &&
      within(temp,-50,160) && within(ambient,-90,80) && within(load,0,100) &&
      within(watts,0,2000) && sensor(other,2000) && sensor(rpm,50000))) return false;
    const k = [minute,chip,mode].join("/");
    if (seen.has(k)) return false;
    seen.add(k);
    return true;
  });
}

export default {
  async fetch(req, env) {
    const url = new URL(req.url);
    if (url.pathname !== "/v1/report" || req.method !== "POST") return empty(404);
    if (url.protocol !== "https:") return empty(426);
    if (!/^application\/json(;|$)/i.test(req.headers.get("Content-Type") || "")) return empty(415);
    const length = Number(req.headers.get("Content-Length"));
    if (!Number.isInteger(length) || !within(length, 1, maxBodyBytes)) return empty(413);
    const limit = await env.LIMITER.limit({key:req.headers.get("CF-Connecting-IP") || "unknown"});
    if (!limit.success) return empty(429);
    if (!req.body) return empty(400);
    let p;
    const reader = req.body.getReader();
    const body = new Uint8Array(length);
    let offset = 0;
    try {
      for (let chunk = await reader.read(); !chunk.done; chunk = await reader.read()) {
        if (offset + chunk.value.length > length) {
          await reader.cancel();
          return empty(413);
        }
        body.set(chunk.value, offset);
        offset += chunk.value.length;
      }
      if (offset !== length) return empty(400);
      p = JSON.parse(new TextDecoder("utf-8", {fatal: true}).decode(body));
    } catch { return empty(400); }
    if (!valid(p)) return empty(400);
    await env.DB.prepare("INSERT OR IGNORE INTO reports(id,part,payload) VALUES(?,?,?)")
      .bind(p.id,p.part,JSON.stringify(p.rows)).run();
    return empty(204);
  },
  async scheduled(_,env) {
    await env.DB.prepare("DELETE FROM reports WHERE received <= unixepoch() - 89*86400").run();
  }
};
