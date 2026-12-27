using System.Text;

namespace Eufelia.FieldNode.Runtime;

/// <summary>The lab page. One response with no outside files, so it works on a classroom LAN without internet.</summary>
internal static class LabPanel
{
    // The source keeps its indentation and script comments. The page does not send them.
    public static readonly byte[] Html = Encoding.UTF8.GetBytes(string.Join('\n', $"""
        <!doctype html>
        <html lang="en">
        <head>
        <meta charset="utf-8">
        <meta name="viewport" content="width=device-width,initial-scale=1">
        <title>Eufelia BACnet Simulator</title>
        <style>
        {LabPanelCss.Text}
        </style>
        </head>
        <body>
        <header id="top">
        <div class="brand">
        <svg width="28" height="28" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.6" stroke-linecap="round" stroke-linejoin="round" aria-hidden="true"><path d="M3.2 3.4H20.8"/><path d="M12 6.4L7.0 6.4L6.3 6.5L5.6 6.8L5.0 7.1L4.5 7.6L4.1 8.1L3.7 8.6L3.4 9.2L3.3 9.8L3.2 10.4L3.3 11.0L3.4 11.6L3.6 12.1L3.9 12.6L4.2 13.0L4.6 13.4L5.1 13.7L5.5 13.9L6.0 14.0L6.5 14.1L7.0 14.1L7.5 14.0L7.9 13.8L8.3 13.6L8.7 13.3L8.9 12.9L9.2 12.6L9.4 12.2L9.5 11.8L9.5 11.4L9.5 11.0L9.4 10.6L9.3 10.3L9.1 9.9L8.9 9.7L8.6 9.4L8.3 9.2L8.0 9.1L7.7 9.0L7.3 9.0L7.0 9.0L6.7 9.0L6.4 9.2L6.1 9.3L5.9 9.5L5.7 9.7L5.6 9.9L5.4 10.2L5.4 10.5L5.3 10.7L5.4 11.0L5.4 11.3L5.5 11.5L5.6 11.7L5.8 11.9L5.9 12.1L6.1 12.2L6.4 12.3L6.6 12.3L6.8 12.4L7.0 12.3M12 6.4L17.0 6.4L17.7 6.5L18.4 6.8L19.0 7.1L19.5 7.6L19.9 8.1L20.3 8.6L20.6 9.2L20.7 9.8L20.8 10.4L20.7 11.0L20.6 11.6L20.4 12.1L20.1 12.6L19.8 13.0L19.4 13.4L18.9 13.7L18.5 13.9L18.0 14.0L17.5 14.1L17.0 14.1L16.5 14.0L16.1 13.8L15.7 13.6L15.3 13.3L15.1 12.9L14.8 12.6L14.6 12.2L14.5 11.8L14.5 11.4L14.5 11.0L14.6 10.6L14.7 10.3L14.9 9.9L15.1 9.7L15.4 9.4L15.7 9.2L16.0 9.1L16.3 9.0L16.7 9.0L17.0 9.0L17.3 9.0L17.6 9.2L17.9 9.3L18.1 9.5L18.3 9.7L18.4 9.9L18.6 10.2L18.6 10.5L18.7 10.7L18.6 11.0L18.6 11.3L18.5 11.5L18.4 11.7L18.2 11.9L18.1 12.1L17.9 12.2L17.6 12.3L17.4 12.3L17.2 12.4L17.0 12.3"/><path d="M9.8 15.4V21M14.2 15.4V21"/></svg>
        <div><h1>Eufelia BACnet Simulator</h1><span>Simulated controllers</span></div>
        </div>
        <div class="picker">
        <button class="btn quiet" id="template" aria-haspopup="menu" aria-expanded="false" aria-controls="templates" aria-label="Active template"><span id="templatename">Built-in lab</span><svg class="chev down" viewBox="0 0 24 24" aria-hidden="true"><path d="m9 18 6-6-6-6"/></svg></button>
        <div class="menu" id="templates" role="menu" aria-label="Templates" hidden></div>
        </div>
        <dl class="cells" aria-label="Simulator health">
        <div class="cell" id="netcell"><dt id="adapter">Network</dt><dd id="ip" role="status">Connecting</dd></div>
        <div class="cell" id="tempcell"><dt id="tempname">CPU</dt><dd id="temp">N/A</dd></div>
        <div class="cell" id="ramcell"><dt>RAM</dt><dd id="ram">--</dd></div>
        <div class="cell" id="stripcell"><dt class="sr">Host system</dt><dd><button id="strip" title="Open System monitor"><i class="dot" id="stripdot"></i><b id="stripmode">WAITING</b><span>CPU <b id="stripcpu">--</b></span><span>RAM <b id="stripram">--</b></span><span>NET <b id="stripnet">--</b></span><span>DISK <b id="stripdisk">--</b></span><span id="stripgpu" hidden>GPU <b id="stripgpuuse">--</b></span></button></dd></div>
        <div class="cell" id="tickcell" hidden><dt>Tick</dt><dd id="tick">--</dd></div>
        <div class="cell wide" id="trafficcell"><div class="traffic"><span>RX</span><b id="rx">--</b><span>TX</span><b id="tx">--</b></div>
        <svg id="spark" viewBox="0 0 100 28" preserveAspectRatio="none" role="img" aria-label="Packets per second, last 60 seconds"><path id="sparkrx"/><path id="sparktx"/></svg></div>
        </dl>
        <div class="acts"><button class="btn quiet" id="guide" aria-pressed="false">Connect Guide</button><button class="btn main" id="iam">Broadcast I-Am</button></div>
        <div id="clock" role="group" aria-label="Simulated clock and schedule">
        <div class="now"><b id="simtime">--</b><span id="simphase"></span></div>
        <div class="seg dark" id="speeds" role="group" aria-label="Clock speed">
        <button value="0" aria-pressed="false">Pause</button><button value="1" aria-pressed="false">1x</button><button value="10" aria-pressed="false">10x</button><button value="60" aria-pressed="false">60x</button><button value="300" aria-pressed="false">300x</button>
        </div>
        <div class="jumps" id="jumps" role="group" aria-label="Jump to a time">
        <button class="btn quiet" value="6"><b>06:00</b> Warmup</button><button class="btn quiet" value="10"><b>10:00</b> Occupied</button><button class="btn quiet" value="22"><b>22:00</b> Setback</button><button class="btn quiet" value="sat"><b>Sat</b> Weekend</button>
        </div>
        </div>
        </header>
        <main id="work">
        <section id="fleet" aria-labelledby="fleettitle">
        <h2 id="fleettitle" class="sr">Simulated controllers</h2>
        <div class="tools">
        <label class="search"><svg viewBox="0 0 24 24" aria-hidden="true"><circle cx="11" cy="11" r="7"/><path d="m20 20-4-4"/></svg><input id="search" type="search" placeholder="Search name, ID, vendor, network" aria-label="Search controllers" autocomplete="off" spellcheck="false"></label>
        <div class="seg" id="views" role="group" aria-label="View">
        <button value="table" aria-pressed="false">Fleet Table</button><button value="grid" aria-pressed="true">Clean Grid</button><button value="tree" aria-pressed="false">Network Tree</button>
        </div>
        <div class="filters" id="groups" role="group" aria-label="System group"></div>
        </div>
        <div class="stage">
        <div id="grid" class="scroll"></div>
        <div id="table" class="scroll list headed" role="grid" aria-label="Controllers" tabindex="0" hidden><div class="entry head" role="row" id="columns"></div><div class="rows" role="rowgroup"></div></div>
        <div id="tree" class="scroll list" role="tree" aria-label="BACnet networks" tabindex="0" hidden><div class="rows" role="none"></div></div>
        <div class="empty" id="none" hidden><p id="nonetext"></p><button class="btn" id="reset">Show all controllers</button></div>
        </div>
        </section>
        <button class="btn" id="reopen" aria-controls="inspector" hidden><svg viewBox="0 0 24 24" aria-hidden="true"><rect x="3" y="4" width="18" height="16" rx="3"/><path d="M14.5 4v16"/></svg><span id="reopenname">Inspect</span></button>
        <aside id="inspector" aria-label="Selected controller">
        <div id="edge" role="separator" aria-orientation="vertical" aria-label="Inspector width" aria-valuemin="420" aria-valuemax="860" tabindex="0" title="Drag to resize. Double-click for the standard width."></div>
        <div class="title"><i class="dot" id="idot"></i><h2 id="iname">Loading controllers</h2><span id="iid" class="soft"></span><b id="istate"></b><button id="close" aria-label="Close inspector" title="Close (Esc)"><svg viewBox="0 0 24 24" aria-hidden="true"><path d="m6 6 12 12M18 6 6 18"/></svg></button></div>
        <p class="facts" id="facts"></p>
        <div class="trend"><div class="bar"><span id="trendname">Trend</span><span id="trendrange" class="soft"></span><b id="trendvalue">--</b></div>
        <svg id="trend" viewBox="0 0 100 40" preserveAspectRatio="none" role="img" aria-label="Trend of the selected point"><path class="area"/><path class="line"/><line y1="0" y2="40" visibility="hidden"/></svg></div>
        <div class="scroll headed" id="pointscroll">
        <table id="points"><thead><tr><th>Point</th><th class="val">Value</th><th class="new">Behavior</th><th class="new"><abbr title="Out of service">OOS</abbr></th></tr></thead><tbody id="rows"></tbody></table>
        <details><summary>Fault points</summary><p id="faultpoints"></p></details>
        <details><summary>BACnet services supported</summary><p>Who-Is and I-Am, Who-Has and I-Have, ReadProperty, ReadPropertyMultiple, ReadRange, WriteProperty, WritePropertyMultiple, SubscribeCOV, GetEventInformation, GetAlarmSummary, AcknowledgeAlarm, TimeSynchronization, DeviceCommunicationControl, ReinitializeDevice</p></details>
        </div>
        <section id="writebar" aria-label="Selected point" hidden>
        <div class="bar"><h3 id="pname"></h3><span class="soft" id="pref"></span><b id="pvalue"></b><button class="btn small" id="pedit" aria-haspopup="dialog">Edit behavior</button></div>
        <p id="pstatus"></p>
        <p class="note" id="nowrite" hidden>This version cannot write from the page. Write from YABE at priority 8.</p>
        <div class="locked" id="locked" hidden><p id="lockedtext"></p><button class="btn" id="unlock">Enable OOS to override</button></div>
        <div id="writer" hidden>
        <div class="send"><span class="measure"><input id="newvalue" inputmode="decimal" autocomplete="off" spellcheck="false" aria-describedby="newunit"><span id="newunit"></span></span><button class="btn main" id="send">Write at P8 (Operator)</button><button class="btn" id="release">Release P8</button></div>
        <p class="issue" id="writeissue" role="alert"></p>
        <div id="array">
        <div class="bar"><h3 id="arrayname">BACnet Priority Array</h3><span class="soft">ASHRAE 135 · 1 highest → 16 lowest</span></div>
        <div class="seg" id="quick" role="group" aria-labelledby="arrayname">
        <button value="1" aria-pressed="false">P1 · Life Safety</button><button value="8" aria-pressed="true">P8 · Manual Operator</button><button value="10" aria-pressed="false">P10 · Control</button><button value="16" aria-pressed="false">P16 · Default</button><button id="allslots" aria-expanded="false" aria-controls="slots">All 1–16 <svg class="chev down" viewBox="0 0 24 24" aria-hidden="true"><path d="m9 18 6-6-6-6"/></svg></button>
        </div>
        <div id="slots" role="group" aria-label="All 16 priorities" hidden></div>
        </div>
        </div>
        </section>
        </aside>
        </main>
        <section id="drawer" aria-label="Engineering tools">
        <div id="grip" role="separator" aria-orientation="horizontal" aria-label="Drawer height" tabindex="0"></div>
        <div class="tabs">
        <div role="tablist" aria-label="Engineering tools">
        <button role="tab" id="tab-studio" aria-controls="studio" aria-selected="false">Templates &amp; JSON Studio</button>
        <button role="tab" id="tab-faults" aria-controls="faults" aria-selected="false" tabindex="-1">Fault Lab</button>
        <button role="tab" id="tab-feed" aria-controls="feed" aria-selected="false" tabindex="-1">Live Wire Feed</button>
        <button role="tab" id="tab-monitor" aria-controls="monitor" aria-selected="false" tabindex="-1">System monitor</button>
        <button role="tab" id="tab-connect" aria-controls="connect" aria-selected="false" tabindex="-1">Connect Guide</button>
        </div>
        <span class="soft" id="facility"></span>
        <button class="btn small" id="fold" aria-expanded="false">Open</button>
        </div>
        <div class="decks">
        <div id="studio" role="tabpanel" aria-labelledby="tab-studio" hidden>
        <div class="presets scroll" id="presets"></div>
        <div class="editor">
        <div class="bar"><h3 id="jsonname">Template JSON</h3><span class="soft" id="jsonstate"></span>
        <button class="btn small" id="reload">Reload current</button><button class="btn small" id="upload">Upload .json</button><button class="btn small" id="download">Download JSON</button><button class="btn small" id="validate">Validate JSON</button><button class="btn small main" id="apply">Apply Live to Simulator</button></div>
        <textarea id="json" class="scroll" spellcheck="false" autocomplete="off" autocapitalize="off" wrap="off" aria-label="Template JSON" aria-describedby="jsonresult"></textarea>
        <div id="jsonresult" role="status"></div>
        <input id="file" type="file" accept=".json,application/json" hidden aria-label="Template file">
        </div>
        </div>
        <div id="faults" class="scroll" role="tabpanel" aria-labelledby="tab-faults" hidden>
        <div class="bar"><span class="soft">Apply to</span><button class="btn small" id="target" popovertarget="targets" aria-haspopup="dialog"><span id="targetname">All controllers</span><svg class="chev down" viewBox="0 0 24 24" aria-hidden="true"><path d="m9 18 6-6-6-6"/></svg></button><span id="active" role="status">No fault is active.</span><button class="btn small" id="clear" disabled>Clear all faults</button></div>
        <div class="faultgroups" id="faultgroups"></div>
        <div class="menu" id="targets" popover role="dialog" aria-label="Controller for the fault"><label class="search"><svg viewBox="0 0 24 24" aria-hidden="true"><circle cx="11" cy="11" r="7"/><path d="m20 20-4-4"/></svg><input id="targetfind" type="search" placeholder="Search controllers" aria-label="Search controllers for the fault" autocomplete="off" spellcheck="false"></label>
        <div class="scroll" id="targetlist" role="listbox" aria-label="Controllers"><p class="soft" id="targetnone" hidden>No controller matches your search.</p><div class="rows" role="none"></div></div></div>
        </div>
        <div id="feed" role="tabpanel" aria-labelledby="tab-feed" hidden>
        <div class="scroll headed" id="wire" tabindex="0" aria-label="BACnet packets, newest first" hidden>
        <table id="wiretable"><thead><tr><th>Time</th><th>Dir</th><th>Peer</th><th>Device</th><th>Service</th><th class="sum">Summary</th><th>Bytes</th></tr></thead><tbody id="packets"></tbody></table>
        </div>
        <p class="empty" id="wireempty">Waiting for the first packet. Search for devices in YABE and the Who-Is appears here.</p>
        </div>
        <div id="monitor" class="scroll" role="tabpanel" aria-labelledby="tab-monitor" hidden>
        <div class="bar"><i class="dot" id="feeddot"></i><b id="feedmode" role="status">Connecting</b><span class="soft">Charts show the last 60 seconds</span><span class="soft" id="nogpu" hidden>GPU: None detected on this host</span><button class="btn small" id="pause">Pause stream</button></div>
        <div class="meters" id="meters">
        <article class="meter" id="cpucard"></article>
        <article class="meter" id="memorycard"></article>
        <article class="meter" id="networkcard"></article>
        <article class="meter" id="diskcard"></article>
        </div>
        </div>
        <div id="connect" class="scroll" role="tabpanel" aria-labelledby="tab-connect" hidden>
        <div class="guide">
        <article><header><h3>BACnet/IP client</h3><button class="btn small" data-copy="client">Copy steps</button></header>
        <ol id="client"><li>Select an adapter on <span data-net>the same LAN as this simulator</span>.</li>
        <li>Send a global Who-Is to include devices behind the virtual router.</li>
        <li>Read Present_Value on a point and inspect the traffic in Wireshark.</li></ol>
        <p>No devices? Send a unicast request to <b class="mono" data-address>this address</b>.</p></article>
        <article><header><h3>YABE</h3><button class="btn small" data-copy="yabe">Copy steps</button></header>
        <ol id="yabe"><li>Click the green + button (Add device).</li>
        <li>Under BACnet/IP, select this computer's address on <span data-net>the same LAN as this simulator</span> and UDP port <span data-port>47808</span>. Click Start.</li>
        <li>Right-click the new network and select Send WhoIs. Click a controller to list its points.</li></ol>
        <p>Every value is simulated, so you can write to any setpoint here.</p></article>
        <article><header><h3>HTTP API</h3><button class="btn small" data-copy="cli">Copy commands</button></header>
        <ol id="cli"><li>Check readiness.<code id="statuscmd"></code></li>
        <li>Read devices and points.<code id="devicescmd"></code></li>
        <li>Stream host telemetry.<code id="streamcmd"></code></li></ol>
        <p>Run these commands in a terminal with curl.</p></article>
        </div>
        </div>
        </div>
        </section>
        <div id="scrim"></div>
        <dialog id="behavior" aria-labelledby="bname">
        <header><h2 id="bname"></h2><span class="soft" id="bdevice"></span></header>
        <div class="scroll" id="bbody"><div class="kinds" id="kinds" role="group" aria-label="Behavior type"></div><div class="form" id="bform"></div></div>
        <footer><p class="issue" id="bissue" role="alert"></p><button class="btn" id="bcancel">Cancel</button><button class="btn main" id="bapply">Apply Live</button></footer>
        </dialog>
        <div id="toast" role="status"></div>
        <script>
        {LabPanelJs.Text}
        </script>
        </body>
        </html>
        """.Split('\n').Select(line => line.TrimStart()).Where(line => !line.StartsWith("// ", StringComparison.Ordinal))));
}
