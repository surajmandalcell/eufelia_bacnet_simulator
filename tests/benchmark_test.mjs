// Run with: node --test tests/benchmark_test.mjs
// Recomputes the benchmark claims from both CSV files, without using the page's own grouping.
import assert from "node:assert/strict";
import { readFileSync } from "node:fs";
import test from "node:test";
import vm from "node:vm";

const read = name => readFileSync(new URL("../" + name, import.meta.url), "utf8");
const page = read("benchmark.html");

function trials(file) {
  // Four Pi trials have no swap reading: the cell is blank here and the key is absent on the page.
  const cell = (name, text) => name === "group" ? text : text === "" ? undefined : Number(text);
  const [head, ...lines] = read(file).trim().split(/\r?\n/).map(line => line.split(","));
  return lines.map(cells => Object.fromEntries(head.map((name, i) => [name, cell(name, cells[i])])));
}

function embedded(name) {
  const line = page.split("\n").find(text => text.startsWith(`const ${name} = `));
  return JSON.parse(line.slice(`const ${name} = `.length).replace(/;\s*$/, ""));
}

// The same shape the page builds: loads in ascending order, each with its trials.
function loads(rows, wanted) {
  const own = rows.filter(row => Object.entries(wanted).every(([key, value]) => row[key] === value));
  return [...new Set(own.map(row => row.rate))].sort((a, b) => a - b)
    .map(rate => ({ rate, trials: own.filter(row => row.rate === rate) }));
}

function pageRules() {
  const block = page.match(/\/\* -+ on-time loads -+ \*\/([\s\S]*?)\/\* Where each/);
  assert.ok(block, "the on-time rules are missing from benchmark.html");
  return vm.runInNewContext(`(() => {${block[1]} return { onTime, topLoad, missesBelowTop, onTimeShare }; })()`);
}

function gapRules() {
  const block = page.match(/(const fate = [\s\S]*?)const broken/);
  assert.ok(block, "the gap rules are missing from benchmark.html");
  return vm.runInNewContext(`(() => {${block[1]} return { highLoads, gap, gapParts, gapText }; })()`);
}

const main = { group: "Refresh", n: 4096, cadence: 15, workers: 3 };
const platforms = [
  { name: "Pi Zero 2 W", file: "ceiling.csv", data: "DATA", count: 82, top: 20000, misses: [] },
  { name: "Windows", file: "windows.csv", data: "WINDOWS_DATA", count: 90, top: 50000, misses: [[18000, 3, 71252, 72000], [20000, 3, 78316, 80000]] },
];

for (const platform of platforms) {
  const rows = trials(platform.file);

  test(`${platform.name}: ${platform.count} trials in nine configurations match the page data`, () => {
    assert.equal(rows.length, platform.count);
    assert.equal(new Set(rows.map(row => [row.group, row.n, row.cadence, row.workers].join())).size, 9);

    const shown = embedded(platform.data).rows;
    assert.equal(shown.length, rows.length);
    rows.forEach((row, i) => {
      for (const [key, value] of Object.entries(row)) {
        assert.equal(shown[i][key] ?? undefined, value, `trial row ${i + 1}, ${key}`);
      }
    });
  });

  test(`${platform.name}: the top on-time load and the misses below it match the CSV`, () => {
    const ladder = loads(rows, main);
    const late = ladder.flatMap(load => load.trials).filter(row =>
      row.completed_window / row.offered < .99 || row.offered !== row.sent || row.sent !== row.completed);
    const top = Math.max(...ladder.map(load => load.rate).filter(rate => !late.some(row => row.rate === rate)));
    const below = late.filter(row => row.rate < top);

    assert.equal(top, platform.top);
    assert.deepEqual(below.map(row => [row.rate, row.trial, row.completed_window, row.offered]), platform.misses);
    for (const row of below) {
      assert.equal(row.unsent + row.missing, 0);
      assert.equal(row.completed, row.offered);
    }

    const rules = pageRules();
    assert.equal(rules.topLoad({ loads: ladder }).rate, top);
    assert.deepEqual(Array.from(rules.missesBelowTop({ loads: ladder }), load => load.rate), below.map(row => row.rate));
  });

  test(`${platform.name}: the high-load gap is offered minus replies, split into late, lost and unsent`, () => {
    const { highLoads, gap, gapParts, gapText } = gapRules();
    for (const row of rows) {
      const name = `${row.group} ${row.rate}, trial ${row.trial}`;
      const parts = Array.from(gapParts(row), part => part.v * row.seconds);
      [row.completed - row.completed_window, row.missing, row.unsent].forEach((count, i) =>
        assert.ok(Math.abs(parts[i] - count) < 1e-6, `${name}, part ${i}`));
      assert.ok(Math.abs(gap(row) - (row.rate - row.rps)) < .001, name);
      const shown = gapText(row), short = row.rate - Math.round(row.rps);
      assert.equal(shown, short ? short.toLocaleString("en-US") : row.completed_window < row.offered ? "<1" : "0", name);
    }

    const kinds = [...new Set(rows.map(row => JSON.stringify({ group: row.group, n: row.n, cadence: row.cadence, workers: row.workers })))];
    for (const kind of kinds) {
      const ladder = loads(rows, JSON.parse(kind)), shown = Array.from(highLoads({ loads: ladder }), load => load.rate);
      const high = ladder.map(load => load.rate).filter(rate => rate >= 18000);
      assert.deepEqual(shown, high.length ? high : [ladder.at(-1).rate], kind);
    }
  });
}

test("Windows: one 30,000 reads/s trial passed on delivery with 792 ms p95", () => {
  const trial = trials("windows.csv").find(row => row.group === "Refresh" && row.cadence === 15 && row.rate === 30000 && row.trial === 3);
  assert.equal(trial.p95, 792);
  assert.equal(pageRules().onTime(trial), true);
});

test("a share just under 99% is never rounded up to 99%", () => {
  const { onTime, onTimeShare } = pageRules();
  const trial = { completed_window: 98999, offered: 100000, unsent: 0, missing: 0 };
  assert.equal(onTime(trial), false);
  assert.equal(onTimeShare(trial), "98.99%");
});

test("without scripting, the page links both CSV files and keeps the Pi tab current", () => {
  const fallback = page.match(/<noscript>([\s\S]*?)<\/noscript>/)[1];
  assert.match(fallback, /href="\.\/ceiling\.csv" download/);
  assert.match(fallback, /href="\.\/windows\.csv" download/);
  assert.match(page, /id="piTab" aria-current="page"/);
});
