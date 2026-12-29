"use strict";
// Offline synthetic samples only. Exercise the exact embedded code, with no device or network access.
const fs = require("node:fs");
const assert = require("node:assert/strict");
const vm = require("node:vm");
const source = fs.readFileSync(__dirname + "/Peer.html", "utf8").split("<script>")[1].split("</script>")[0];
new vm.Script(source);
const createMicGate = vm.runInNewContext("(" + source.slice(
  source.indexOf("function createMicGate("), source.indexOf("async function openAudioGraph(")) + ")");

for (const [rate, size] of [[16000,512],[44100,1024],[48000,1024]]) {
  const ms = 1000*size/rate;
  let lowered = false, speech = 0, speechEnds = 0, hints = [], volume = [], acknowledge = true;
  const gate = createMicGate(rate, size, (kind, value) => {
    if (kind === "duck") { lowered = value === "on"; volume.push(value); }
    if (kind === "duck" && lowered && acknowledge) gate.duckReady();
    if (kind === "speech") speech++;
    if (kind === "speech-end") speechEnds++;
    if (kind === "mic-silent") hints.push(value);
  });
  const run = (a, protect) => gate.process(new Float32Array(size).fill(a), protect)[0];
  const reset = () => { gate.reset(); speech=0; speechEnds=0; hints=[]; volume=[]; };
  const forMs = (duration, step) => {
    for (let frame=0; frame*ms < duration; ++frame) step(frame*ms);
  };

  // A player starts between two polls. Its acoustic leakage follows the volume drop.
  forMs(620, t => assert.equal(run(lowered ? 0.024 * 0.04 : 0.024, t >= 70), 0));
  assert.equal(speech, 0);
  assert.equal(lowered, false);
  assert.equal(volume[0], "on");
  assert.equal(volume[1], "off");
  reset();

  // A delayed or stalled UI cannot turn unattenuated playback into a verified onset.
  acknowledge = false;
  forMs(420, () => assert.equal(run(0.025, true), 0));
  assert.equal(speech, 0);
  acknowledge = true;
  reset();

  // A real near-end voice persists when the speaker is attenuated. Keep the initial syllable.
  let first = 0;
  forMs(640, t => {
    const output = run(t === 0 ? 0.031 : 0.018, true);
    if (output && !first) first = output;
  });
  assert.ok(Math.abs(first - 0.031) < 0.00001, "initial syllable lost");
  assert.equal(speech, 1);
  assert.equal(lowered, true);
  forMs(420, () => run(0.0005, true));
  assert.equal(lowered, true);
  forMs(460, () => run(0.021, true));
  assert.equal(speech, 2);
  forMs(840, () => run(0.0005, true));
  assert.deepEqual(volume, ["on","off"]);
  assert.equal(lowered, false);
  assert.equal(speechEnds, 2, "exactly one local-end marker per completed utterance");
  reset();

  // A strong first vowel followed by much softer syllables must not be
  // mistaken for a speaker whose level dropped with the application.
  let heard = false;
  forMs(600, t => {
    const sample = t < 70 ? 0.19 : t < 200 ? 0.007 : 0.016;
    if (run(sample,true) > 0.18) heard = true;
  });
  assert.equal(speech, 1);
  assert.ok(heard, "lost emphasized initial syllable");
  reset();

  // Mid-command notification. All voiced blocks survive exactly once.
  const sent = [], received = [];
  forMs(1200, t => {
    const input = t < 700 ? 0.02 + t/100000 : 0;
    if (input) sent.push(Math.fround(input));
    const out = run(input, t >= 300 && t < 650);
    if (out) received.push(out);
  });
  assert.deepEqual(received, sent);
  assert.equal(speech, 1);
  assert.deepEqual(volume, ["on","off"]);
  reset();

  // Mute during verification. No pre-mute frame can escape on resume.
  forMs(75, () => run(0.04, true));
  assert.equal(lowered, true);
  gate.reset();
  assert.equal(lowered, false);
  forMs(6400, () => assert.equal(run(0, false), 0));
  run(0.001, false);
  assert.deepEqual(hints, ["yes","no"]);
  assert.equal(speech, 0);
  reset();

  // Withheld background must not be replayed when a player stops.
  forMs(500, () => assert.equal(run(0.001, true), 0));
  forMs(300, () => assert.equal(run(0, false), 0));
  console.log("Microphone gate passed at " + rate + " Hz");
}
