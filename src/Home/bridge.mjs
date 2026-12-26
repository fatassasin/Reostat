// Link to Mi Home, run by Reostat as `node -e`. Uses the account already authorised for xgg.
// stdin, one JSON object per line; closing it ends the process:
//   {"cmd":"discover"}
//   {"cmd":"watch","lamps":[did...],"sensor":did|null}   what automatic brightness follows
//   {"cmd":"open","dids":[did...]}                        devices on screen; [] when the page closes
//   {"cmd":"set","did":..,"siid":..,"piid":..,"value":..} the only command that changes anything
import { createInterface } from 'node:readline';

const core = await import(process.env.REOSTAT_XGG_CORE);
const transport = core.createCloudTransport({ timeoutMs: 10000 });
const api = new core.CloudClient(transport);
const INTERVAL_MS = 3000;
const CLOUD_CACHE = 1, DEVICE_DIRECT = 2;

const send = (message) => process.stdout.write(JSON.stringify(message) + '\n');
const describe = (error) => ({
  auth: /auth|login|credential/i.test(`${error?.name} ${error?.message}`),
  message: String(error?.message ?? error).slice(0, 200),
});
const fail = (error) => send({ type: 'error', ...describe(error) });

const kindOf = (device) => (device.spec_type ?? '').split(':')[3] ?? '';
const gangOf = (did) => {
  const [, parent, siid] = /^(.+)\.s(\d+)$/.exec(did) ?? [];
  return parent && { parent, siid: Number(siid) };
};
const specs = new Map();
async function propertiesOf(did) {
  if (!specs.has(did)) specs.set(did, (await api.deviceSpec({ did })).properties);
  return specs.get(did);
}

async function read(wanted, datasource) {
  const values = [];
  for (let i = 0; i < wanted.length; i += 20) {
    const params = wanted.slice(i, i + 20).map(({ did, siid, piid }) => ({ did, siid, piid }));
    values.push(...await transport.request('/miotspec/prop/get', { params, datasource }));
  }
  return ({ did, siid, piid }) => values.find((v) => v.did === did && v.siid === siid && v.piid === piid && v.code === 0 && v.value !== undefined);
}

// ---- discovery ----

const CONTROLLABLE = new Set(['light', 'night-light', 'switch', 'outlet', 'air-conditioner', 'air-condition-outlet', 'fan', 'air-purifier', 'air-fresh',
  'humidifier', 'dehumidifier', 'heater', 'electric-blanket', 'water-heater', 'curtain', 'airer', 'window-opener']);
const MAY_SENSE_LIGHT = new Set(['motion-sensor', 'occupancy-sensor', 'illumination-sensor', 'light-sensor', 'night-light', 'temperature-humidity-sensor']);

async function discover() {
  const devices = (await api.listDevices()).filter((d) => !d.did.startsWith('group.'));
  const found = [];
  // A multi-gang switch is listed once per gang as `<did>.s<siid>` and once more as a whole.
  const split = new Set(devices.map((d) => gangOf(d.did)?.parent));
  for (const d of devices) {
    if (split.has(d.did)) continue;
    const kind = kindOf(d);
    let lux = false;
    if (MAY_SENSE_LIGHT.has(kind)) {
      try { lux = (await propertiesOf(d.did)).some((p) => p.name === 'illumination' && p.access.includes('read')); } catch { /* no published spec */ }
    }
    if (lux || CONTROLLABLE.has(kind)) {
      found.push({ did: d.did, name: d.name, model: d.model, home: d.home ?? '', room: d.room ?? '', kind, online: !!d.isOnline, controllable: CONTROLLABLE.has(kind), lux });
    }
  }
  send({ type: 'devices', devices: found });
}

// ---- what automatic brightness follows ----

async function pollAmbient({ lamps, sensor }) {
  if (sensor) {
    const lux = (await propertiesOf(sensor)).find((p) => p.name === 'illumination');
    const target = { did: sensor, siid: lux.siid, piid: lux.piid };
    // Battery sensors sleep and cannot be asked; the cloud keeps the last value they reported.
    const reply = (await read([target], CLOUD_CACHE))(target);
    if (!reply) throw new Error('The sensor has no illumination value yet');
    return { type: 'lux', did: sensor, lux: reply.value, at: reply.updateTime ?? 0 };
  }
  const wanted = [];
  for (const did of lamps) {
    const properties = await propertiesOf(did);
    for (const [field, name] of [['on', 'on'], ['brightness', 'brightness'], ['kelvin', 'color-temperature']]) {
      const p = properties.find((x) => x.serviceName === 'light' && x.name === name && x.access.includes('read'));
      if (p) wanted.push({ did, field, siid: p.siid, piid: p.piid, max: p.valueRange?.[1] || 100 });
    }
  }
  const valueOf = await read(wanted, DEVICE_DIRECT);
  return {
    type: 'lamps',
    lamps: lamps.map((did) => {
      const lamp = { did, reachable: false, on: false, brightness: 0, kelvin: 0 };
      for (const w of wanted.filter((x) => x.did === did)) {
        const reply = valueOf(w);
        if (!reply) continue;
        lamp.reachable = true;
        lamp[w.field] = w.field === 'brightness' ? Math.round((reply.value * 100) / w.max) : reply.value;
      }
      return lamp;
    }),
  };
}

// ---- device controls ----

const ROLES = [
  ['on', 'on'], ['brightness', 'brightness'], ['color-temperature', 'kelvin'], ['target-temperature', 'temperature'],
  ['target-humidity', 'humidity'], ['mode', 'mode'], ['fan-level', 'level'], ['heat-level', 'level'],
  ['target-position', 'position'], ['motor-control', 'motor'],
];
const AUXILIARY = /indicator|screen|alarm|lock|sensor|custom|management|cfg|extension|yl-|yeelight|night|backlight|match/;
const NO_MODE = new Set(['light', 'night-light', 'switch', 'outlet', 'curtain', 'airer']);

function controlsOf(did, kind, properties) {
  const controls = [];
  const gang = gangOf(did);
  for (const [name, role] of ROLES) {
    for (const p of properties) {
      if (gang && p.siid !== gang.siid) continue;
      if (p.name !== name || AUXILIARY.test(p.serviceName) || !p.access.includes('write')) continue;
      if (role === 'mode' && NO_MODE.has(kind) || role === 'level' && kind === 'air-purifier') continue;
      if (role !== 'on' && controls.some((c) => c.role === role)) continue;
      const control = { target: gang?.parent ?? did, siid: p.siid, piid: p.piid, role, readable: p.access.includes('read') };
      if (p.format === 'bool') control.type = 'switch';
      else if (p.valueList?.length) {
        control.type = 'choice';
        control.options = p.valueList.map((v) => ({ value: v.value, name: v.description ?? '', comment: v.comment ?? '' }));
      } else if (p.valueRange) {
        control.type = 'range';
        [control.min, control.max, control.step] = p.valueRange;
      } else continue;
      controls.push(control);
    }
  }
  return controls;
}

let shown = [];
async function openPage(dids) {
  const devices = [];
  const all = dids.length ? await api.listDevices() : [];
  for (const did of dids) {
    const device = all.find((d) => d.did === did);
    if (!device) continue;
    try { devices.push({ did, online: !!device.isOnline, controls: controlsOf(did, kindOf(device), await propertiesOf(did)) }); } catch { /* no published spec */ }
  }
  shown = devices.flatMap((d) => d.controls.filter((c) => c.readable).map(({ target, siid, piid }) => ({ did: target, siid, piid })));
  if (dids.length) send({ type: 'controls', devices });
}

async function pollPage() {
  const direct = await read(shown, DEVICE_DIRECT);
  const missing = shown.filter((w) => !direct(w));
  const cached = missing.length ? await read(missing, CLOUD_CACHE) : () => undefined;
  return {
    type: 'values',
    values: shown.map((w) => ({ ...w, reply: direct(w) ?? cached(w) })).filter((w) => w.reply)
      .map(({ did, siid, piid, reply }) => ({ did, siid, piid, value: reply.value })),
  };
}

// ---- polling ----

function poller(work) {
  let timer, run = 0, failures = 0, job;
  const tick = async (mine) => {
    try {
      const message = await work(job);
      if (mine !== run) return;
      failures = 0;
      send(message);
    } catch (error) {
      if (mine !== run) return;
      failures++;
      fail(error);
    }
    timer = setTimeout(tick, Math.min(60000, INTERVAL_MS * 2 ** Math.min(failures, 5)), mine);
  };
  return (next) => {
    clearTimeout(timer);
    run++;
    job = next;
    failures = 0;
    if (next) tick(run);
  };
}
const followAmbient = poller(pollAmbient);
const followPage = poller(pollPage);

let ambient = null;
let page = 0;
const commands = {
  discover,
  watch: ({ lamps, sensor }) => followAmbient(ambient = lamps.length || sensor ? { lamps, sensor } : null),
  open: async ({ dids }) => {
    const mine = ++page;
    followPage(null);
    await openPage(dids);
    if (mine === page && shown.length) followPage({});
  },
  set: async ({ did, siid, piid, value }) => {
    try {
      const { code } = await api.setProperty({ did }, { siid, piid }, value);
      if (code !== 0 && code !== 1) throw new Error(`Mi Home answered ${code}`);
      send({ type: 'set', did, siid, piid, ok: true });
      if (ambient && !ambient.sensor) followAmbient(ambient);
    } catch (error) {
      send({ type: 'set', did, siid, piid, ok: false, ...describe(error) });
    }
  },
};

createInterface({ input: process.stdin })
  .on('line', (line) => {
    const message = JSON.parse(line);
    Promise.resolve(commands[message.cmd]?.(message)).catch(fail);
  })
  .on('close', () => process.exit(0));
