import test from 'node:test';
import assert from 'node:assert/strict';
import { replayScene } from '../FlappyServer/wwwroot/js/replays.js';

const chunk = {
  frames: [
    [1188, 101, 4, 1, 7, [[7, 90, 220, 0, 0, -1, -1, 0], [8, 90, 320, 0, 0, -1, -1, 0]]],
    [1200, 113, 4, 2, 8, [[7, 90, 232, 0.2, 1, -1, 1196, 1]]],
    [1206, 119, 5, 1, 8, [[7, 90, 249, 0.3, 1, 1206, 1196, 1]]],
  ],
  pipes: { 4: [500, 230, 140], 5: [900, 253, 138] },
  styles: [['default', 0, false], ['robin', 1, false]],
};

test('replay positions and fixed pipe geometry interpolate across a chunk boundary', () => {
  const scene = replayScene(chunk, 1197);
  assert.equal(scene.distance, 110);
  assert.deepEqual(scene.pipes, [{ X: 390, GapY: 230, Gap: 140 }]);
  assert.equal(scene.players[0].x, 200);
  assert.equal(scene.players[0].y, 229);
  assert.equal(scene.players[0].flap, 1196);
});

test('scrubbing applies the piloting, roster, score and collision from the recorded frame', () => {
  const before = replayScene(chunk, 1199);
  const handoff = replayScene(chunk, 1200);
  const collision = replayScene(chunk, 1206);
  assert.equal(before.pilotId, 7);
  assert.equal(before.players.length, 2);
  assert.equal(before.players[0].score, 0);
  assert.equal(handoff.pilotId, 8);
  assert.deepEqual(handoff.players.map(p => [p.id, p.skin, p.score, p.dead]), [[7, 'robin', 1, false]]);
  assert.equal(collision.players[0].dead, true);
  assert.equal(collision.pipes.length, 1);
});
