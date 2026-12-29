// Run with: node --test tests/benchmark_test.mjs
// Recomputes the benchmark claims from the CSV files, without using the page's own grouping.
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

// Runs the page's own scripts against a minimal document and returns its elements by id.
function render(search = "") {
  class Node {
    constructor(tag) { Object.assign(this, { tag, kids: [], attrs: {}, style: {}, dataset: {}, clientWidth: 800 }); }
    get text() { return this.kids.map(kid => kid.text ?? kid).join(""); }
    set textContent(value) { this.kids = [value]; }
    classList = { add() {}, remove() {}, toggle() {} };
    setAttribute(name, value) { this.attrs[name] = String(value); }
    removeAttribute(name) { delete this.attrs[name]; }
    append(...kids) { this.kids.push(...kids); }
    after() {}
    replaceChildren(...kids) { this.kids = kids; }
    addEventListener() {}
    querySelectorAll() { return []; }
    all(tag) { return this.kids.flatMap(kid => kid instanceof Node ? [...(kid.tag === tag ? [kid] : []), ...kid.all(tag)] : []); }
  }
  const ids = new Map([...page.matchAll(/<(\w+)[^>]* id="(\w+)"([^>]*)>/g)].map(([, tag, id, rest]) =>
    [id, Object.assign(new Node(tag), { hidden: / hidden/.test(rest) })]));
  const document = {
    getElementById: id => ids.get(id) ?? null, createElement: tag => new Node(tag), createElementNS: (_, tag) => new Node(tag),
    querySelector: () => null, querySelectorAll: () => [],
  };
  const context = vm.createContext({ document, location: { search, hash: "" }, URLSearchParams, addEventListener() {}, innerWidth: 1280, innerHeight: 800 });
  for (const [, script] of page.matchAll(/<script>([\s\S]*?)<\/script>/g)) vm.runInContext(script, context);
  return ids;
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

test("Pi 15 s bursts: nine trials, sorted by load then trial, match the page data and add up", () => {
  const rows = trials("ceiling_15s.csv");
  assert.deepEqual(rows.map(row => [row.rate, row.trial]), [20000, 22000, 30000].flatMap(rate => [1, 2, 3].map(trial => [rate, trial])));
  assert.deepEqual(embedded("BURST_DATA").rows, rows);
  for (const row of rows) {
    const name = `${row.rate}, trial ${row.trial}`;
    assert.deepEqual([row.n, row.cadence, row.workers, row.seconds, row.grace], [4096, 15, 3, 15, 3], name);
    assert.equal(row.offered, row.rate * row.seconds, name);
    assert.equal(row.completed + row.missing + row.unsent, row.offered, name);
    assert.ok(Math.abs(row.completed_window / row.seconds - row.rps) < .001, name);
    assert.equal(pageRules().onTime(row), row.rate === 20000, name);
    // The queue empties before the limit, or the limit stops it with reads still unsent.
    assert.equal(row.drain >= row.grace, row.unsent > 0, name);
  }
});

test("Pi 15 s bursts: the table shows the CSV medians and stays off the Windows tab", () => {
  const rows = trials("ceiling_15s.csv");
  const mid = (rate, get) => rows.filter(row => row.rate === rate).map(get).sort((a, b) => a - b)[1];
  const each = get => [20000, 22000, 30000].map(rate => mid(rate, get));
  const count = value => value.toLocaleString("en-US");

  const ids = render(), table = ids.get("runs");
  const cells = Object.fromEntries(table.all("tr").map(line => [line.all("th")[0].text, line.all(line.all("td").length ? "td" : "th").map(cell => cell.text)]));
  const reads = name => cells[name].map(text => text.split(" ")[0]);
  assert.equal(ids.get("longer").hidden, false);
  assert.deepEqual(cells["Offeredreads/s"].slice(1), ["20,000", "22,000", "30,000"]);
  assert.deepEqual(cells.Result, ["On time ≥99% in every trial", "Delayed queue cleared in 0.97 s", "Queue limit reached sending stopped after 3 s"]);
  assert.deepEqual(reads("On timeduring the burst"), each(row => row.completed_window).map(count));
  assert.deepEqual(reads("Lateafter the burst"), each(row => row.offered - row.completed_window - row.unsent - row.missing).map(count));
  assert.deepEqual(reads("Never sent"), each(row => row.unsent).map(count));
  assert.deepEqual(reads("Lost"), each(row => row.missing).map(count));
  assert.deepEqual(cells["On timeduring the burst"].map(text => text.split(" ")[1]), [">99.9%", "94%", "68.5%"]);
  assert.deepEqual(cells["95% latency"], ["7 ms", "911 ms", "5.39 s"]);
  assert.deepEqual(cells["Host CPUall programs"], each(row => row.host).map(value => value.toFixed(1) + "%"));
  assert.deepEqual(cells["Server memory"], each(row => row.ram).map(value => value.toFixed(1) + " MiB"));
  assert.match(ids.get("longerLegend").text, /between 20,000 and 22,000 reads\/s/);
  // The columns of the table add up to the scheduled reads.
  [300000, 330000, 450000].forEach((offered, i) => assert.equal(
    ["On timeduring the burst", "Lateafter the burst", "Never sent", "Lost"].reduce((sum, name) => sum + Number(reads(name)[i].replaceAll(",", "")), 0), offered));

  assert.equal(ids.get("stats").all("dd")[0].text, "20,000reads/s");
  assert.equal(render("?platform=windows").get("longer").hidden, true);
});

test("without scripting, the page links every CSV file and keeps the Pi tab current", () => {
  const fallback = page.match(/<noscript>([\s\S]*?)<\/noscript>/)[1];
  assert.match(fallback, /href="\.\/ceiling_15s\.csv" download/);
  assert.match(fallback, /href="\.\/ceiling\.csv" download/);
  assert.match(fallback, /href="\.\/windows\.csv" download/);
  assert.match(page, /id="piTab" aria-current="page"/);
});
