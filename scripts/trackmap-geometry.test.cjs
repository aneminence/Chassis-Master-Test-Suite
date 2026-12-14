const assert = require('node:assert/strict');
const fs = require('node:fs');
const vm = require('node:vm');
const test = require('node:test');
const source = fs.readFileSync(require('node:path').join(__dirname, '../Assets/TrackMap3D/trackmap.js'), 'utf8');
function extract(name) {
  const start = source.indexOf(`  function ${name}(`);
  assert.ok(start >= 0, name);
  const end = source.indexOf('\n  }', start) + 4;
  return source.slice(start, end);
}
function harness() {
  const context = vm.createContext({});
  vm.runInContext(`
    const groundTrackLiftMeters = 0, recordedTrackLiftMeters = 10;
    const maxGroundChunkPoints = 512, cursorBoxHalfHeightM = 0.75, cursorBoxLengthM = 5;
    const viewer = { scene: { globe: { getHeight: () => 100 } } };
    const sceneState = { altitudeMode: 'ground', tracks: [
      { id: 1, hasAltitude: true, baseline: 100, points: [[0, 0, 100], [0.002, 0, 140]] }
    ] };
    const Cesium = {
      Cartographic: { fromDegrees: (longitude, latitude) => ({ longitude, latitude }) },
      Cartesian3: { fromDegrees: (longitude, latitude, height) => ({ longitude, latitude, height }) },
      Math: { toRadians: x => x * Math.PI / 180 },
      HeadingPitchRoll: class { constructor(h) { this.heading = h; } },
      Transforms: { headingPitchRollQuaternion: (_p, hpr) => hpr.heading }
    };
    ${['isGroundMode', 'trackUsesGroundHeights', 'displayHeight', 'trackDisplayHeightNear', 'cursorTrack', 'cursorOrientation', 'cursorPitch', 'cursorPosition', 'trackChunks'].map(extract).join('\n')}
  `, context);
  return code => vm.runInContext(code, context);
}
test('Ground has no artificial altitude offset', () => {
  const run = harness();
  assert.equal(run('trackDisplayHeightNear(0.001, 0)'), 0);
  assert.equal(run('trackDisplayHeightNear(0.001, 0.0001)'), 0);
});
test('Recorded/Ground switching and no-altitude fallback share displayHeight', () => {
  const run = harness();
  run("sceneState.altitudeMode = 'recorded'");
  assert.equal(run('trackDisplayHeightNear(0.001, 0)'), 130);
  run('sceneState.tracks[0].hasAltitude = false');
  assert.equal(run('trackDisplayHeightNear(0.001, 0)'), 0);
  assert.equal(run('trackDisplayHeightNear(0, 0, [])'), undefined);
});
test('GPS cardinal headings align box X with north/east/south/west in ENU', () => {
  const run = harness();
  for (const [heading, east, north] of [[0, 0, 1], [90, 1, 0], [180, 0, -1], [270, -1, 0]]) {
    const angle = run(`cursorOrientation({}, { heading: ${heading} })`);
    // Cesium HPR rotates around negative Z, starting at local X (east).
    assert.ok(Math.abs(Math.cos(angle) - east) < 1e-12);
    assert.ok(Math.abs(-Math.sin(angle) - north) < 1e-12);
  }
});

test('vehicle bottom, rather than top, coincides with track height in both modes', () => {
  const run = harness();
  const point = '{ trackId: 1, longitude: 0.001, latitude: 0, altitude: 999 }';
  let result = run(`cursorPosition(${point})`);
  assert.equal(result.useGround, true);
  // RELATIVE_TO_GROUND: Cesium adds half-height itself; the input is bottom clearance.
  assert.equal(result.height, 0);
  run("sceneState.altitudeMode = 'recorded'");
  result = run(`cursorPosition(${point})`);
  assert.equal(result.useGround, false);
  assert.equal(result.height - 0.75, 130);
});
test('bounded ground chunks cover all segments without gaps and reject duplicate positions', () => {
  const run = harness();
  run('const points = Array.from({length: 1200}, (_, i) => [i / 10000, 0, 100])');
  const chunks = run('trackChunks(points, true)');
  assert.equal(chunks.length, 3);
  assert.ok(chunks.every(c => c.length <= 512));
  assert.equal(chunks.reduce((n, c) => n + c.length - 1, 0), 1199);
  for (let i = 1; i < chunks.length; i++)
    assert.deepEqual(chunks[i - 1].at(-1), chunks[i][0]);
  assert.equal(run('trackChunks([[0,0,0], [0,0,1], [1,0,0]], true)[0].length'), 2);
  assert.equal(run('trackChunks(points, false).length'), 1);
  assert.equal(run('trackChunks([[0,0,0], [0,0,0]], true).length'), 0);
});
function sceneHarness() {
  const context = vm.createContext({});
  vm.runInContext(`
    let sceneState = { altitudeMode: 'ground', tracks: [] }, gateState = [];
    let lastAltitudeMode = null, lastDatasetKey = '', trackRenderRevision = 0, lastGateRenderKey = '';
    let trackEntityIds = new Set(), gateEntityIds = new Set();
    let cursorPoint, compareCursorPoints = [];
    const trackRenderKeys = new Map(), maxGroundChunkPoints = 512;
    const groundTrackLiftMeters = 0, recordedTrackLiftMeters = 10;
    const text = { waiting: 'waiting', missing: count => count + ' missing' };
    const items = new Map();
    let adds = 0, removes = 0, renders = 0;
    const viewer = {
      entities: {
        get values() { return [...items.values()]; },
        getById: id => items.get(id),
        add: entity => {
          adds++;
          if (entity.polyline) {
            let value = entity.polyline.clampToGround;
            Object.defineProperty(entity.polyline, 'clampToGround', {
              get: () => ({getValue: () => value}), set: next => { value = next; }
            });
          }
          items.set(entity.id, entity); return entity;
        },
        remove: entity => { removes++; return items.delete(entity.id); },
        removeById: id => { removes++; return items.delete(id); }
      },
      scene: { requestRender: () => { renders++; } }
    };
    const Cesium = {
      Cartesian3: { fromDegreesArrayHeights: values => values },
      Color: { BLACK: 'black', fromCssColorString: s => s },
      PolylineOutlineMaterialProperty: class { constructor(o) { Object.assign(this, o); } }
    };
    let noticeText, noticeAtEdge;
    function setNotice(message, edge) { noticeText = message; noticeAtEdge = edge; }
    function fit() {}
    function setCursor() {}
    function setCursors() {}
    function refreshGateLegend() {}
    function upsertGateMarker() {}
    ${['isGroundMode', 'trackUsesGroundHeights', 'displayHeight', 'trackChunks',
      'clearTrackEntities', 'updateTracks', 'trackDisplayHeightNear', 'upsertGatePolyline', 'updateGates'].map(extract).join('\n')}
  `, context);
  return code => vm.runInContext(code, context);
}
test('unchanged scene messages keep geometry identities and skip gate rebuilds', () => {
  const run = sceneHarness();
  run(`sceneState.tracks = [{id: 7, hasAltitude: true, color: '#ff0000',
    points: Array.from({length: 1200}, (_, i) => [i / 10000, 0, 100])}];
    gateState = [{id: 1, lon0: .05, lat0: -.001, lon1: .05, lat1: .001}];
    updateTracks();
    const originalPositions = items.get('track-7-0').polyline.positions;`);
  assert.equal(run('adds'), 4); // Three track chunks and one gate.
  assert.equal(run("items.get('track-7-0').polyline.clampToGround.getValue()"), true);
  assert.equal(run("items.get('gate-1').polyline.zIndex"), 10);
  assert.equal(run("items.get('track-7-0').polyline.zIndex"), 0);
  run('for (let i = 0; i < 100; i++) { updateTracks(); updateGates(); }');
  assert.equal(run('adds'), 4);
  assert.equal(run('removes'), 0);
  assert.equal(run("items.get('track-7-0').polyline.positions === originalPositions"), true);
});
test('mode switches replace ground chunks and clear obsolete entities', () => {
  const run = sceneHarness();
  run(`sceneState.tracks = [{id: 7, hasAltitude: true, points:
    Array.from({length: 1200}, (_, i) => [i / 10000, 0, 100])}];
    gateState = [{id: 1, lon0: .05, lat0: -.001, lon1: .05, lat1: .001}];
    updateTracks(); sceneState.altitudeMode = 'recorded'; updateTracks();`);
  assert.equal(run("items.has('track-7-1')"), false);
  assert.equal(run("items.get('track-7-0').polyline.clampToGround.getValue()"), false);
  assert.equal(run("items.get('gate-1').polyline.clampToGround.getValue()"), false);
  assert.equal(run("items.get('gate-1').polyline.positions[2]"), 110.05);
  run("sceneState.altitudeMode = 'ground'; updateTracks()");
  assert.equal(run("items.has('track-7-2')"), true);
  assert.equal(run("items.get('gate-1').polyline.clampToGround.getValue()"), true);
  run('sceneState.tracks = []; gateState = []; updateTracks()');
  assert.equal(run('items.size'), 0);
});

test('live append updates only the tail chunk and leaves ground gates in place', () => {
  const run = sceneHarness();
  run(`const pts = Array.from({length: 1100}, (_, i) => [i / 10000, 0, 0, i]);
    sceneState.tracks = [{id: 0, points: pts, isLive: true, hasAltitude: false}];
    gateState = [{id: 1, lon0: .05, lat0: -.001, lon1: .05, lat1: .001}];
    updateTracks();
    const first = items.get('track-0-0').polyline.positions;
    const tail = items.get('track-0-2').polyline.positions;
    const gate = items.get('gate-1').polyline.positions;
    pts.push([.11, 0, 0, 1100]); updateTracks(1100);`);
  assert.equal(run("items.get('track-0-0').polyline.positions === first"), true);
  assert.equal(run("items.get('track-0-2').polyline.positions === tail"), false);
  assert.equal(run("items.get('gate-1').polyline.positions === gate"), true);
  assert.equal(run("noticeText"), "");
  run("sceneState.altitudeMode = 'recorded'; updateTracks()");
  assert.equal(run("noticeText"), "1 missing");
  assert.equal(run("noticeAtEdge"), true);
  run("sceneState.tracks[0].hasAltitude = true; updateTracks()");
  assert.equal(run("noticeText"), "");
});

test('Ground slope follows rendered terrain and tilted bottom plane stays on slope', () => {
  const run = harness();
  run('viewer.scene.globe.getHeight = p => 100 + p.latitude * 111320 * 0.5');
  const up = run('cursorPosition({trackId: 1, longitude: 0.001, latitude: 0, heading: 0})');
  assert.ok(Math.abs(up.pitch - Math.atan(0.5)) < 1e-10);
  assert.ok(Math.abs((up.height + 0.75) * Math.cos(up.pitch) - 0.75) < 1e-10);
  const down = run('cursorPosition({trackId: 1, longitude: 0.001, latitude: 0, heading: 180})');
  assert.ok(Math.abs(down.pitch + up.pitch) < 1e-10);
  run('viewer.scene.globe.getHeight = () => undefined');
  assert.equal(run('cursorPosition({trackId: 1, longitude: 0.001, latitude: 0}).pitch'), 0);
});
test('Recorded slope uses track altitude instead of DEM', () => {
  const run = harness();
  run("sceneState.altitudeMode = 'recorded'");
  const result = run('cursorPosition({trackId: 1, longitude: 0.001, latitude: 0, heading: 90})');
  assert.ok(Math.abs(result.pitch - Math.atan(40 / (0.002 * 111320))) < 1e-10);
  assert.ok(Math.abs((result.height - 130) * Math.cos(result.pitch) - 0.75) < 1e-10);
});

function clickHarness() {
  const run = sceneHarness();
  run(`
    const messages = [];
    const window = { chrome: { webview: { postMessage: m => messages.push(m) } } };
    let followPanDragged = false;
    viewer.camera = { getPickRay: p => p };
    viewer.scene.globe = { pick: ray => ray };
    Cesium.Cartographic = { fromCartesian: p => ({
      longitude: p.x * Math.PI / 180, latitude: p.y * Math.PI / 180
    }) };
    Cesium.Math = { toDegrees: a => a * 180 / Math.PI };
    Cesium.Cartesian3.fromDegreesArrayHeights = a =>
      Array.from({length: a.length / 3}, (_, i) => a.slice(i * 3, i * 3 + 3));
    // Oblique view: the terrain intersection is not the elevated point under the mouse.
    Cesium.SceneTransforms = { worldToWindowCoordinates: (scene, p) =>
      ({ x: p[0] + p[2] / 1000, y: p[1] }) };
    sceneState.sceneRevision = 37;
    function click(id, x, y = 0) {
      messages.length = 0;
      viewer.scene.pick = () => id && { id: typeof id === 'string' ? items.get(id) || {id} : id };
      handleSceneClick({ position: {x, y} });
      return messages[0] && JSON.stringify(messages[0]);
    }
    const notice = { get textContent() { return noticeText; } };
    text.ambiguousPick = 'Ambiguous';
    let dismissNotice, cursorAnimation;
    function setTimeout(fn) { dismissNotice = fn; }
    const compareCursorEntities = new Map(), chaseVehicle = false;
    const cursorBoxLengthM = 5, cursorBoxWidthM = 2, cursorBoxHeightM = 1.5;
    Cesium.Cartesian3 = Object.assign(class {}, Cesium.Cartesian3);
    Cesium.HeightReference = { NONE: 0 };
    Cesium.Color.fromCssColorString = color => ({ withAlpha: () => color });
    function clearVehicleCursor() {}
    function applyCursorBox() {}
    ${extract('clearCompareCursorEntities')}
    ${extract('setCursors')}
    function cursorPosition() { return { pitch: 0 }; }
    function absoluteCursorPosition() {}
    function cursorOrientation() {}
    function applyVehiclePose() {}
    ${extract('setCursor')}
    ${extract('nearestChunkSample')}
    ${extract('handleSceneClick')}
  `);
  return run;
}

test('ground out-and-back: the picked chunk wins over an overlapping pass or selected trial', () => {
  const run = clickHarness();
  run(`const pts = Array.from({length: 704}, (_, i) => [Math.min(i, 800 - i) / 10000, 0, 0, i]);
    sceneState.tracks = [{id: 1, points: [[0,0,0,0],[.01,0,0,1]]}, {id: 3, points: pts}];
    sceneState.selectedTrackId = 1; updateTracks();`);
  for (const [chunk, x, sampleIndex] of [[1,.01,700], [0,.01,100], [0,.0289,511], [1,.0289,511]]) {
    if (sampleIndex === 511) run('setCursor({trackId: 3, sampleIndex: 511})');
    assert.deepEqual(JSON.parse(run(`click("track-3-${chunk}", ${x})`)),
      { type: 'sampleSelected', trackId: 3, sceneRevision: 37, sampleIndex });
  }
  assert.equal(JSON.parse(run('click("track-1-0", .01)')).trackId, 1);
});

test('ground: closest rendered segment, not a nearby unrelated vertex; preserve sparse source indices', () => {
  const run = clickHarness();
  run(`sceneState.tracks = [{id: 2, points: [
    [0,0,0,8], [0,0,5,9], [.01,0,0,18], [.006,.0001,0,34]]}]; updateTracks();`);
  assert.equal(JSON.parse(run('click("track-2-0", .006)')).sampleIndex, 18);
  assert.equal(JSON.parse(run('click("track-2-0", 0)')).sampleIndex, 8);
  run('viewer.scene.globe.pick = () => undefined');
  assert.equal(run('click("track-2-0", .005)'), undefined);
});

test('recorded height: use shown polyline including lift, not the ray through it to the ground', () => {
  const run = clickHarness();
  run(`sceneState.altitudeMode = "recorded";
    sceneState.tracks = [{id: 0, hasAltitude: true, points: [
      [0,0,10,10], [.02,0,10,20], [.04,0,10,40]]}]; updateTracks();`);
  assert.equal(JSON.parse(run('click("track-0-0", .04)')).sampleIndex, 20);
  run('viewer.scene.globe.pick = () => undefined');
  assert.equal(JSON.parse(run('click("track-0-0", .06)')).sampleIndex, 40);
  run('Cesium.SceneTransforms.worldToWindowCoordinates = () => undefined');
  assert.equal(run('click("track-0-0", .06)'), undefined);
});

test('stale, hidden, invalid and non-track picks never select another sample; preserve gates and drag', () => {
  const run = clickHarness();
  run(`const t = {id: 0, points: [[0,0,0,10], [.01,0,0,40]]};
    sceneState.tracks = [t]; updateTracks();
    const stale = items.get("track-0-0");
    t.isVisible = false; updateTracks();`);
  assert.equal(run('click(stale, 0)'), undefined);
  run('t.isVisible = true; updateTracks()');
  assert.equal(run('click(stale, 0)'), undefined);
  for (const id of [undefined, 'track-0-1', 'track-0-0-bad', 'vehicle']) {
    assert.equal(run(`click(${JSON.stringify(id)}, 0)`), undefined);
  }
  assert.deepEqual(JSON.parse(run('click("gate-marker-abc", 0)')), {type: 'gateSelected', gateId: 'abc'});
  assert.equal(run('followPanDragged = true; click("track-0-0", 0)'), undefined);
  assert.equal(JSON.parse(run('click("track-0-0", 0)')).sampleIndex, 10);
  run('t.points[0][3] = -1; updateTracks()');
  assert.equal(run('click("track-0-0", 0)'), undefined);
});

test('live chunks follow raw block boundaries across empty blocks and refresh on append', () => {
  const run = clickHarness();
  run(`const pts = Array.from({length: 1024}, (_, i) =>
      [i <= 511 ? i / 10000 : i <= 1022 ? .0511 : .01, 0, 0, i]);
    sceneState.tracks = [{id: 0, points: pts, isLive: true}]; updateTracks();`);
  assert.equal(run('click("track-0-1", .01)'), undefined);
  assert.equal(JSON.parse(run('click("track-0-2", .01)')).sampleIndex, 1023);
  run('pts.push([.009,0,0,1024]); sceneState.sceneRevision++; updateTracks(1024)');
  assert.deepEqual(JSON.parse(run('click("track-0-2", .009)')),
    {type: 'sampleSelected', trackId: 0, sampleIndex: 1024, sceneRevision: 38});
});

test('a hidden entity cannot be picked; a dateline crossing is not a segment through Greenwich', () => {
  const run = clickHarness();
  run(`sceneState.tracks = [{id: 4, points: [
      [179.99,.001,0,1],[-179.99,.001,0,2], [-.001,.001,0,3], [.001,.001,0,4]]}];
    updateTracks();`);
  assert.equal(JSON.parse(run('click("track-4-0", -179.99, .001)')).sampleIndex, 2);
  assert.equal(JSON.parse(run('click("track-4-0", .00075, .001)')).sampleIndex, 4);
  run('items.get("track-4-0").show = false');
  assert.equal(run('click("track-4-0", .001, .001)'), undefined);
});

test('partial projection: keep a visible endpoint but never bridge clipped vertices or jump to a distant pass', () => {
  const run = clickHarness();
  run(`sceneState.altitudeMode = "recorded";
    sceneState.tracks = [{id: 0, hasAltitude: true, points: [
      [0,0,10,10], [.01,0,10,20], [.02,0,10,30], [.03,0,10,40], [.04,0,10,50]]}];
    Cesium.SceneTransforms.worldToWindowCoordinates = (scene, p) =>
      p[0] > 0 && p[0] < .03 ? undefined : { x: p[0] * 10000, y: 0 };
    updateTracks();`);
  assert.equal(JSON.parse(run('click("track-0-0", 0)')).sampleIndex, 10);
  assert.equal(run('click("track-0-0", 200)'), undefined);
  assert.equal(JSON.parse(run('click("track-0-0", 370)')).sampleIndex, 50);
});

test('coincident passes within one recorded entity require a decisive cursor on the current trial and revision', () => {
  const run = clickHarness();
  run(`const pts = Array.from({length: 704}, (_, i) => [Math.min(i, 800 - i) / 10000, 0, 10, i]);
    sceneState.altitudeMode = "recorded";
    sceneState.tracks = [{id: 3, hasAltitude: true, points: pts}]; updateTracks();`);
  assert.equal(run('click("track-3-0", .03)'), undefined); // 100 and 700 project together.
  assert.equal(run('noticeText'), 'Ambiguous');
  assert.equal(run('dismissNotice(); noticeText'), '');
  assert.equal(run('setCursor({trackId: 1, sampleIndex: 700}); click("track-3-0", .03)'), undefined);
  assert.equal(run('setCursor({trackId: 3, sampleIndex: 400}); click("track-3-0", .03)'), undefined);
  for (const [cursor, sample] of [[110,100], [690,700]]) {
    run(`setCursor({trackId: 3, sampleIndex: ${cursor}})`);
    assert.equal(JSON.parse(run('click("track-3-0", .03)')).sampleIndex, sample);
  }
  run('sceneState.sceneRevision++; updateTracks()');
  assert.equal(run('click("track-3-0", .03)'), undefined); // Prior scene's cursor was redrawn.
  assert.equal(JSON.parse(run('click("track-3-0", .06)')).sampleIndex, 400); // Shared vertex.
  run('for (const p of pts.slice(401)) p[1] = .001; updateTracks()');
  assert.equal(JSON.parse(run('click("track-3-0", .03, .001)')).sampleIndex, 700);
});

test('only one current comparison cursor on the picked track can resolve a tie', () => {
  const run = clickHarness();
  run(`sceneState.altitudeMode = "recorded";
    sceneState.tracks = [{id: 3, hasAltitude: true, points: [
      [0,0,10,1], [.01,0,10,2], [0,0,10,3]]}];
    updateTracks();
    const first = {trackId: 3, sampleIndex: 1}, last = {trackId: 3, sampleIndex: 3};
    setCursors([first, last]);`);
  assert.equal(run('click("track-3-0", .02)'), undefined);
  run('setCursors([{trackId: 4, sampleIndex: 1}, last])');
  assert.equal(JSON.parse(run('click("track-3-0", .02)')).sampleIndex, 3);
  run('sceneState.sceneRevision++; updateTracks()');
  assert.equal(run('click("track-3-0", .02)'), undefined);
});

test('both samples at a projected vertical endpoint participate in tie breaking', () => {
  const run = clickHarness();
  run(`sceneState.altitudeMode = "recorded";
    sceneState.tracks = [{id: 3, hasAltitude: true, points: [
      [0,0,10,1], [.01,0,10,2], [.01,0,20,3]]}];
    Cesium.SceneTransforms.worldToWindowCoordinates = (_, p) => ({x: p[0], y: p[1]});
    updateTracks();`);
  assert.equal(run('click("track-3-0", .01)'), undefined);
  for (const sampleIndex of [2, 3]) {
    run(`setCursor({trackId: 3, sampleIndex: ${sampleIndex}})`);
    assert.equal(JSON.parse(run('click("track-3-0", .01)')).sampleIndex, sampleIndex);
  }
});
