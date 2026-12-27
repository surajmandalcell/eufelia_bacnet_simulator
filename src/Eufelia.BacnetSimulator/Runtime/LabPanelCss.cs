namespace Eufelia.FieldNode.Runtime;

internal static class LabPanelCss
{
    // One accent. Color otherwise means state only: green online, amber overridden, red fault.
    // The one exception is a chart with two lines: teal comes in, amber goes out.
    public const string Text = """
        :root{color-scheme:light;--canvas:#F6F8FB;--slate:#0D1520;--line:#E1E7EF;--strong:#CBD5E1;--ink:#17212F;--soft:#56647A;
          --blue:#1F5FC4;--deep:#174A9C;--tint:#EEF4FC;--hover:#EDF1F6;--track:#E4E8EE;
          --face:linear-gradient(#FFF,#FAFBFC);--over:linear-gradient(#FAFBFD,#EFF3F8);--sheen:linear-gradient(#2F70D6,#1F5FC4);--dark:linear-gradient(#2865C8,#174A9C);
          --lift:inset 0 1px 0 rgb(255 255 255/.8),0 1px 1px rgb(15 23 42/.06);--well:inset 0 1px 1px rgb(15 23 42/.05),0 1px 0 rgb(255 255 255/.8);--ok:#23955A;--warn:#8A5300;--amber:#E0930F;--bad:#B3261E;--red:#D43128;--teal:#0E8A83;
          --mono:ui-monospace,'Cascadia Mono','SF Mono',Menlo,Consolas,'DejaVu Sans Mono',monospace}
        *,*::before,*::after{box-sizing:border-box}
        *{outline:none;scrollbar-width:thin;scrollbar-color:transparent transparent}
        :hover{scrollbar-color:rgb(86 100 122/.38) transparent}
        body{display:grid;grid-template:auto minmax(0,1fr) auto/minmax(0,1fr);height:100vh;height:100dvh;margin:0;overflow:hidden;background:var(--canvas);color:var(--ink);font:13px/18px 'Segoe UI Variable Text','Segoe UI',-apple-system,BlinkMacSystemFont,Inter,system-ui,sans-serif;font-variant-numeric:tabular-nums;-webkit-font-smoothing:antialiased}
        h1,h2,h3,p,dl,dd,ol{margin:0;padding:0}
        h2{font-size:15px;line-height:20px;font-weight:600}
        h3{font-size:13px;font-weight:600}
        b{font-weight:600}
        button,input,textarea{font:inherit;color:inherit}
        button,summary{cursor:pointer}
        button:disabled{cursor:default}
        abbr{text-decoration:none}
        [hidden]{display:none!important}
        .soft{color:var(--soft)}
        .mono,.code{font-family:var(--mono);font-size:12px}
        .sr{position:absolute;width:1px;height:1px;overflow:hidden;clip-path:inset(50%)}
        .bar{display:flex;align-items:center;gap:8px;min-width:0}
        .dot{flex:none;width:8px;height:8px;border-radius:50%;background:var(--ok)}
        .dot.warn{background:var(--amber)}
        .dot.bad{background:var(--red)}
        .down main .dot{background:var(--strong)}
        .chev{flex:none;width:14px;height:14px;fill:none;stroke:currentColor;stroke-width:2;stroke-linecap:round;stroke-linejoin:round;transition:transform .15s}
        .chev.down{transform:rotate(90deg)}

        /* One set of controls for every tab. Fields show focus with a soft blue halo, everything else with a fill. */
        .btn{height:30px;padding:0 12px;border:1px solid var(--strong);border-radius:7px;background:var(--face);box-shadow:var(--lift);font-weight:500;white-space:nowrap}
        .btn:hover:not(:disabled),.btn:focus-visible{background:var(--over)}
        .btn:active:not(:disabled){background:#E3E9F1;box-shadow:none}
        .btn:disabled{color:#6B788C;border-color:var(--line);background:#FAFBFC;box-shadow:none}
        .btn.small{height:26px;padding:0 10px;border-radius:6px;font-size:12px}
        .btn.tiny{height:22px;padding:0 8px;border-radius:6px;font-size:11px;line-height:16px}
        .btn.main{border-color:#1B55B0;background:var(--sheen);box-shadow:inset 0 1px 0 rgb(255 255 255/.22),0 1px 2px rgb(15 23 42/.16);color:#fff}
        .btn.main:hover:not(:disabled),.btn.main:focus-visible{background:var(--dark)}
        .btn.main:active:not(:disabled){background:var(--deep);box-shadow:none}
        .btn.main:disabled{border-color:var(--line);background:#E4E9F1;box-shadow:none;color:#5F6D82}
        input:not([type=file]),.field textarea,.measure{height:30px;min-width:0;padding:0 9px;border:1px solid var(--strong);border-radius:7px;background:#fff;box-shadow:var(--well);transition:border-color .15s,box-shadow .15s}
        input:not([type=file]):focus,.field textarea:focus,.measure:focus-within{border-color:#6D9BE0;box-shadow:var(--well),0 0 0 3px rgba(31,95,196,.18)}
        [aria-invalid=true],.measure:has([aria-invalid=true]){border-color:var(--bad)!important;background:#FDEFED!important}
        .seg{display:flex;flex:none;gap:2px;height:30px;padding:2px;border-radius:8px;background:var(--track);box-shadow:inset 0 1px 1px rgb(15 23 42/.05)}
        .seg button{padding:0 10px;border:0;border-radius:6px;background:none;color:var(--soft);font-weight:500;white-space:nowrap;transition:background-color .15s,color .15s,box-shadow .15s}
        .seg button[aria-pressed=false]:is(:hover:not(:disabled),:focus-visible){background:#D8DEE7;color:var(--ink)}
        .seg button[aria-pressed=true]{background:#fff;color:var(--ink);box-shadow:0 0 0 .5px rgb(15 23 42/.08),0 1px 2px rgb(15 23 42/.18)}
        .seg button[aria-pressed=true]:focus-visible{background:var(--tint)}
        .switch{position:relative;flex:none;width:38px;height:22px;padding:0;border:0;border-radius:11px;background:#8391A5;box-shadow:inset 0 1px 2px rgb(15 23 42/.16);transition:background-color .15s}
        .switch::before{content:'';position:absolute;left:2px;top:2px;width:18px;height:18px;border-radius:50%;background:#fff;box-shadow:0 1px 2px rgb(15 23 42/.28);transition:transform .15s}
        .switch:hover:not(:disabled),.switch:focus-visible{background:#647389}
        .switch[aria-checked=true]{background:var(--blue)}
        .switch[aria-checked=true]:is(:hover,:focus-visible){background:var(--deep)}
        .switch[aria-checked=true]::before{transform:translateX(16px)}

        /* Instrument bar */
        #top{position:relative;z-index:6;display:grid;grid-template-columns:auto auto minmax(0,1fr) auto;align-items:center;background:var(--slate);color:#fff}
        .brand{display:flex;align-items:center;gap:10px;height:50px;padding:0 16px}
        .brand svg{flex:none}
        .brand h1{font-size:14px;line-height:18px;font-weight:600;white-space:nowrap}
        .brand span{display:block;color:#A3B1C6;font-size:11px;line-height:14px;white-space:nowrap}
        #top .quiet{border-color:rgb(255 255 255/.22);background:linear-gradient(rgb(255 255 255/.1),rgb(255 255 255/.04));box-shadow:none;color:#E8EEF7}
        #top .quiet:hover:not(:disabled),#top .quiet:focus-visible,#top .quiet[aria-expanded=true]{background:rgb(255 255 255/.16)}
        #top .quiet[aria-pressed=true]:is(*,:hover,:focus-visible){border-color:#fff;background:#fff;color:var(--slate)}
        #top .quiet:disabled{border-color:rgb(255 255 255/.12);background:none;color:#8C9AB0}
        .picker{position:relative}
        #template{display:flex;align-items:center;gap:8px;max-width:230px}
        #templatename{overflow:hidden;text-overflow:ellipsis}
        .menu{position:absolute;z-index:7;left:0;top:calc(100% + 5px);display:grid;min-width:220px;padding:5px;border:1px solid var(--line);border-radius:9px;background:#fff;color:var(--ink);box-shadow:0 12px 32px -8px rgb(13 21 32/.35)}
        .menu button{position:relative;height:30px;padding:0 12px 0 28px;border:0;border-radius:5px;background:none;text-align:left;white-space:nowrap;transition:background-color .1s}
        .menu button:hover:not(:disabled),.menu button:focus-visible{background:var(--hover)}
        .menu button:disabled{color:#6B788C}
        .menu [aria-checked=true]::before{content:'';position:absolute;left:11px;top:9px;width:5px;height:9px;border:solid var(--blue);border-width:0 2px 2px 0;transform:rotate(45deg)}
        .cells{display:flex;justify-content:flex-end;min-width:0;height:30px;padding:0 6px}
        .cell{display:flex;align-items:center;gap:6px;padding:0 12px;box-shadow:inset 1px 0 0 rgb(255 255 255/.12);font-size:12px;white-space:nowrap}
        .cell:first-child{box-shadow:none}
        .cell dt,.traffic span{color:#A3B1C6}
        .cell dd,.traffic b{font-weight:500}
        #netcell::before{content:'';width:7px;height:7px;border-radius:50%;background:#46C980}
        .down #netcell::before{background:#FF8D80}
        .slow dd{color:#FFC36B}
        #stripcell{padding:0 4px}
        #strip{display:flex;align-items:center;height:30px;padding:0 8px;border:0;border-radius:6px;background:none;color:#A3B1C6;transition:background-color .15s}
        #strip:hover,#strip:focus-visible{background:rgb(255 255 255/.12)}
        #strip .dot{margin-right:6px;background:#46C980}
        #strip b{display:inline-block;min-width:4ch;text-align:left;color:#fff;font-weight:500}
        #strip #stripmode{min-width:58px;font-size:11px;letter-spacing:.03em}
        #strip #stripnet{min-width:8ch}
        #strip span+span::before{content:'·';margin:0 7px 0 3px}
        #strip.off b{color:#A3B1C6}
        .beat:not(.off){opacity:.45}
        #strip.off .dot,#monitor .off{opacity:1;background:#8391A5}
        .traffic{display:grid;grid-template-columns:auto minmax(34px,auto);gap:0 6px;font-size:11px;line-height:14px}
        .traffic b{text-align:right}
        #spark{width:84px;height:28px}
        #spark path{fill:none;stroke-width:1.25;vector-effect:non-scaling-stroke;stroke-linejoin:round}
        #sparkrx{stroke:#8FB6F2}
        #sparktx{stroke:#7F8EA5}
        .acts{display:flex;gap:8px;padding:0 16px 0 6px}
        #clock{grid-column:1/-1;display:flex;align-items:center;justify-content:center;gap:16px;height:42px;padding:0 16px;box-shadow:inset 0 1px 0 rgb(255 255 255/.09)}
        .now{display:flex;align-items:baseline;gap:8px;min-width:176px;white-space:nowrap}
        .now b{font-size:16px;letter-spacing:-.01em}
        .now span{color:#A3B1C6}
        .seg.dark{height:28px;background:rgb(255 255 255/.08)}
        .dark button{color:#C0CBDC;font-size:12px}
        .dark button[aria-pressed=false]:is(:hover:not(:disabled),:focus-visible){background:rgb(255 255 255/.12);color:#fff}
        .dark button[aria-pressed=true],.dark button[aria-pressed=true]:focus-visible{background:#E8EEF7;color:var(--slate)}
        .dark button:disabled:not([aria-pressed=true]){color:#8C9AB0}
        .jumps{display:flex;align-items:center;gap:6px}
        .jumps::before{content:'Jump to';margin-right:2px;color:#A3B1C6;font-size:12px;white-space:nowrap}
        .jumps .btn{height:28px;padding:0 9px;font-size:12px;font-weight:400}

        /* Fleet */
        main{position:relative;min-height:0;overflow:clip}
        #fleet{container:fleet/inline-size;display:flex;flex-direction:column;height:100%;min-width:0}
        .tools{display:flex;flex-wrap:wrap;align-items:center;gap:8px 10px;padding:10px 16px}
        .filters{display:flex;order:1;gap:4px}
        .filters button{height:28px;padding:0 10px;border:1px solid var(--strong);border-radius:14px;background:var(--face);color:var(--soft);font-size:12px;font-weight:500;white-space:nowrap}
        .filters button span{margin-left:1px;color:#6B788C;font-weight:400}
        .filters button:hover,.filters button:focus-visible{background:var(--over);color:var(--ink)}
        .filters button[aria-pressed=true]{border-color:#9DBCEB;background:#E3EDFB;color:var(--deep)}
        .filters button[aria-pressed=true] span{color:inherit}
        .filters .alert span{color:var(--bad);font-weight:600}
        .tools .seg{order:2;margin-left:auto}
        .search{position:relative;flex:0 1 300px;min-width:150px}
        .search svg{position:absolute;left:9px;top:8px;width:14px;height:14px;fill:none;stroke:var(--soft);stroke-width:2;stroke-linecap:round;pointer-events:none}
        .search svg{z-index:1}
        .search input{display:block;width:100%;padding:0 8px 0 29px!important;text-overflow:ellipsis;appearance:none}
        ::-webkit-search-cancel-button{filter:grayscale(1);cursor:pointer}
        ::placeholder{color:#6B788C;opacity:1}
        .stage{position:relative;flex:1;min-height:0}
        .stage>*{position:absolute;inset:0}
        .scroll{overflow-y:auto;overscroll-behavior:contain;overflow-anchor:none}
        .scroll.up{mask:linear-gradient(transparent,#000 20px)}
        .scroll.dn{mask:linear-gradient(#000 calc(100% - 20px),transparent)}
        .scroll.up.dn{mask:linear-gradient(transparent,#000 20px calc(100% - 20px),transparent)}
        .headed.up{mask:none}
        .headed.up.dn{mask:linear-gradient(#000 calc(100% - 20px),transparent)}
        .headed.up :is(.head,thead)::after{content:'';position:absolute;left:0;right:0;top:100%;height:20px;background:linear-gradient(#fff,transparent);pointer-events:none}
        .empty{display:flex;flex-direction:column;align-items:center;justify-content:center;gap:12px;padding:24px;color:var(--soft);text-align:center}

        /* The end of each view stays clear of the button that opens the inspector. */
        #grid{padding:0 16px 60px}
        #tree,#table{padding-bottom:60px}
        .net{content-visibility:auto;contain-intrinsic-size:auto 400px;padding:0 2px 16px;margin:0 -2px}
        .net .bar{height:28px;margin-bottom:4px}
        .net .bar :last-child{margin-left:auto}
        .tiles{display:grid;grid-template-columns:repeat(auto-fill,minmax(210px,1fr));gap:12px}
        .tile{display:flex;flex-direction:column;min-width:0;padding:11px 0 0;overflow:hidden;border:1px solid var(--line);border-radius:8px;background:#fff;text-align:left;transition:background-color .15s,border-color .15s}
        .tile:hover{border-color:var(--strong)}
        .tile:focus-visible{background:var(--hover)}
        .tile:active{background:#F1F4F8}
        .tile[aria-pressed=true]{border-color:var(--blue);background:var(--tint)}
        .tile>span{display:flex;align-items:baseline;gap:8px;padding:0 13px}
        .tile .dot{align-self:center}
        .tile .name{flex:1;min-width:0;overflow:hidden;text-overflow:ellipsis;white-space:nowrap}
        .tile .id,.tile .foot{color:var(--soft);font-size:12px}
        .tile .sub{display:block;margin-bottom:9px;padding-left:29px;overflow:hidden;color:var(--soft);font-size:12px;text-overflow:ellipsis;white-space:nowrap}
        .tile .kv{justify-content:space-between;line-height:20px}
        .kv span{overflow:hidden;color:var(--soft);text-overflow:ellipsis;white-space:nowrap}
        .kv b{white-space:nowrap;font-weight:500}
        .kv.first{line-height:26px!important}
        .kv.first b{font-size:19px;font-weight:600;letter-spacing:-.02em}
        .tile .foot{justify-content:space-between;margin-top:auto;padding-top:8px;line-height:16px;white-space:nowrap}
        .tile[data-state=warn] .foot span:first-child{color:var(--warn);font-weight:600}
        .tile[data-state=bad] .foot span:first-child{color:var(--bad);font-weight:600}
        .tile svg{display:block;width:100%;height:24px;margin-top:4px}
        .tile path{vector-effect:non-scaling-stroke;stroke-linejoin:round}
        .tile .line{fill:none;stroke:#8292A9;stroke-width:1.25}
        .tile .area{fill:#F0F3F7}
        .tile[aria-pressed=true] .line{stroke:var(--blue)}
        .tile[aria-pressed=true] .area{fill:#D7E4F8}

        .list{border-top:1px solid var(--line);background:#fff}
        .rows{position:relative}
        .entry,.branch{position:absolute;left:0;right:0;display:grid;align-items:center;height:32px;padding:0 16px;font-size:12px;cursor:pointer}
        .entry{grid-template-columns:62px minmax(100px,1.2fr) minmax(100px,1.6fr) 64px 58px 68px minmax(128px,1.2fr) 30px 62px minmax(92px,.7fr);gap:10px}
        .entry>span,.branch>*{overflow:hidden;text-overflow:ellipsis;white-space:nowrap}
        .odd{background:#FAFBFD}
        :is(.entry,.branch):not(.head):hover{background:var(--hover)}
        :is(.entry,.branch)[aria-selected=true]{background:var(--tint)}
        .list:focus-visible .cursor{background:#D5E2F7}
        .entry .dot{display:inline-block;margin-right:8px}
        .c-name{font-weight:600}
        .c-vendor,.c-net,.c-group,.c-phase{color:var(--soft)}
        .c-cov,.c-traffic{text-align:right}
        .alert .c-status,.alert .state{color:var(--warn);font-weight:600}
        .alert:has(.dot.bad) :is(.c-status,.state){color:var(--bad)}
        .entry.head{position:sticky;z-index:1;top:0;border-bottom:1px solid var(--line);background:#fff;cursor:default}
        .head>span{overflow:visible;color:var(--soft);font-weight:400}
        .head button{position:relative;height:24px;margin:0 -5px;padding:0 5px;border:0;border-radius:5px;background:none;color:inherit;font-weight:500;transition:background-color .15s}
        .head button:hover,.head button:focus-visible{background:var(--hover)}
        .head [aria-sort$=ending] button{color:var(--blue)}
        .head [aria-sort$=ending] button::after{content:'';position:absolute;left:5px;right:5px;bottom:-4px;height:2px;background:var(--blue)}
        .head [aria-sort=descending] button::after{bottom:auto;top:-4px}
        .branch{display:flex;gap:8px;height:30px}
        .branch .dot{overflow:visible}
        .branch .val{flex:none;margin-left:auto}
        .branch .pad{flex:none}
        .branch b{min-width:0}
        .branch .state{flex:none;width:112px;text-align:right;color:var(--soft)}
        .branch.net .state{color:var(--bad)}

        /* Inspector */
        #inspector{container:inspector/size;position:absolute;z-index:4;inset:var(--tools,50px) 0 0 auto;display:flex;flex-direction:column;width:clamp(min(420px,100%),var(--w),min(860px,100%));overflow:hidden;border-radius:12px 0 0 12px;background:#fff;box-shadow:-12px 0 36px rgb(15 23 42/.14),0 0 0 1px #d5dde7;visibility:hidden;transform:translateX(calc(100% + 48px));transition:transform .18s ease-out,visibility .18s}
        .open #inspector{visibility:visible;transform:none}
        #edge{position:absolute;z-index:3;inset:0 auto 0 0;width:8px;cursor:ew-resize;touch-action:none}
        #edge::after{content:'';position:absolute;left:3px;top:calc(50% - 16px);width:3px;height:32px;border-radius:2px;background:#94A3B8;opacity:0;transition:opacity .15s,background-color .15s}
        #edge:is(:hover,:focus-visible)::after,.widen #edge::after{opacity:1}
        .widen #edge::after{background:var(--blue)}
        .widen{cursor:ew-resize;user-select:none}
        #reopen{position:absolute;z-index:2;right:16px;bottom:16px;display:flex;align-items:center;gap:8px;max-width:calc(100% - 32px);height:34px;border-radius:10px;box-shadow:0 0 0 1px rgb(15 23 42/.03),0 8px 24px -6px rgb(15 23 42/.28)}
        #reopen svg,#close svg{flex:none;width:16px;height:16px;fill:none;stroke:var(--soft);stroke-width:1.8;stroke-linecap:round;stroke-linejoin:round}
        #reopen span{overflow:hidden;text-overflow:ellipsis}
        .title{display:flex;flex:none;align-items:center;gap:9px;padding:12px 12px 0 16px}
        .title h2{min-width:0;overflow:hidden;text-overflow:ellipsis;white-space:nowrap}
        #close{display:grid;flex:none;place-items:center;width:28px;height:28px;margin:-2px 0;padding:0;border:0;border-radius:7px;background:none;transition:background-color .15s}
        #close:is(:hover,:focus-visible){background:var(--hover)}
        .facts{flex:none;height:18px;margin:1px 0 10px;padding:0 16px 0 33px;overflow:hidden;color:var(--soft);font-size:12px;text-overflow:ellipsis;white-space:nowrap}
        #istate{margin-left:auto;font-size:12px;white-space:nowrap}
        #istate.warn{color:var(--warn)}
        #istate.bad{color:var(--bad)}
        .trend{flex:none;border-block:1px solid var(--line)}
        .trend .bar{padding:7px 16px 0;white-space:nowrap}
        .trend .bar span{overflow:hidden;font-weight:500;text-overflow:ellipsis}
        .trend .bar .soft{flex:1;min-width:0;font-size:11px;font-weight:400}
        .trend .bar b{font-size:15px}
        #trend{display:block;width:100%;height:40px;margin-top:4px;touch-action:pan-y;cursor:crosshair}
        #trend path{vector-effect:non-scaling-stroke;stroke-linejoin:round;stroke-width:1.5;fill:none;stroke:var(--blue)}
        #trend .area{fill:var(--tint);stroke:none}
        #trend line{stroke:var(--soft);stroke-width:1;vector-effect:non-scaling-stroke}
        #pointscroll{flex:1;min-height:0}
        table{width:100%;border-collapse:collapse}
        th{color:var(--soft);font-size:12px;font-weight:500;text-align:left}
        thead{position:sticky;z-index:1;top:0;background:#fff}
        /* Fixed columns, so a changing value moves nothing sideways. */
        #points{table-layout:fixed}
        #points th{padding:7px 0 5px;white-space:nowrap}
        #points th:nth-child(2){width:122px}
        #points th:nth-child(3){width:152px}
        #points th:nth-child(4){width:60px}
        #points tr>*{padding-inline:6px}
        #points tr>:first-child{padding-left:16px}
        #points tr>:last-child{padding-right:16px}
        #points td{height:32px;padding-block:0;white-space:nowrap}
        #points tbody tr{cursor:pointer;scroll-margin:36px 0 24px}
        #points tbody tr+tr{border-top:1px solid #EEF2F6}
        #points tbody tr:hover{background:#F6F8FB}
        #points tbody tr.picked{background:#eef4fc}
        .picked td:first-child{box-shadow:inset 3px 0 0 #1f5fc4}
        #points .val{text-align:right}
        #points td :is(b,.pick,.kind,.switch,small){vertical-align:middle}
        #points .switch{display:block}
        .pick{display:flex;align-items:baseline;gap:7px;width:100%;height:31px;padding:0;border:0;background:none;line-height:31px;text-align:left}
        .pick span{min-width:0;overflow:hidden;text-overflow:ellipsis}
        .pick:focus-visible span{text-decoration:underline;text-underline-offset:3px}
        .pick small{flex:none;color:var(--soft);font-size:11px}
        .prio{margin-right:7px;padding:1px 5px;border-radius:5px;background:#FCEFD6;color:var(--warn);font-size:11px;font-weight:600}
        .kind{display:inline-block;max-width:100%;height:20px;padding:0 8px;overflow:hidden;border-radius:6px;background:#EEF2F7;color:#43516A;font-size:11px;line-height:20px;text-overflow:ellipsis}
        .picked .kind{background:#DCE8FA}
        .plain .new{display:none}
        .issue{color:var(--bad);font-size:12px;line-height:16px}
        details{border-top:1px solid var(--line)}
        summary{padding:8px 16px;font-weight:500;transition:background-color .15s}
        summary:hover,summary:focus-visible{background:var(--hover)}
        details p{padding:0 16px 10px;color:var(--soft)}

        /* Write bar: one editor for the selected point. */
        #writebar{flex:none;max-height:72%;padding:11px 16px 14px;overflow-y:auto;border-top:1px solid var(--strong);background:#F8FAFC}
        #writebar .bar{white-space:nowrap}
        #writebar h3{overflow:hidden;text-overflow:ellipsis}
        #writebar .soft{font-size:12px}
        #pvalue{margin-left:auto;font-size:15px}
        #pedit{margin-left:4px}
        #pstatus{min-height:18px;color:var(--soft);font-size:12px}
        #pstatus.on{color:var(--warn);font-weight:500}
        .note{margin-top:6px;color:var(--soft)}
        .locked{display:flex;align-items:center;gap:12px;margin-top:9px}
        .locked p{flex:1;color:var(--soft);font-size:12px;line-height:17px}
        .send{display:flex;flex-wrap:wrap;gap:8px;margin-top:9px}
        .measure{display:flex;flex:1 1 130px;padding:0;overflow:hidden}
        .measure input:is(*,:focus){flex:1;width:60px;height:28px;border:0;background:none;box-shadow:none;font-weight:600;text-align:right}
        #newunit{display:flex;align-items:center;padding:0 10px;border-left:1px solid var(--strong);background:#F3F6FA;color:var(--soft);font-size:12px}
        #send{flex:0 0 202px}
        #release{flex:0 0 100px;padding:0}
        #writeissue:not(:empty){margin-top:6px}
        #array{margin-top:12px}
        #array .bar{margin-bottom:6px}
        #array .bar .soft{margin-left:auto}
        #quick button{position:relative;flex:1 1 auto;padding:0 6px;font-size:12px}
        #quick .chev{width:11px;height:11px;vertical-align:-1px}
        #allslots[aria-expanded=true] .chev{transform:rotate(-90deg)}
        #quick .held::before,#slots .held b::after{content:'';display:inline-block;width:6px;height:6px;margin-right:5px;border-radius:50%;background:#B9C3D1;vertical-align:1px}
        #slots .held b::after{margin:0 0 0 5px}
        #quick .held::before{position:absolute;top:3px;right:3px;margin:0}
        #quick .live::before,#slots .live b::after{background:var(--amber)}
        #slots{display:grid;grid-template-columns:repeat(4,minmax(0,1fr));gap:5px;margin-top:7px}
        #slots button{height:38px;padding:0 8px;border:1px solid var(--strong);border-radius:7px;background:var(--face);line-height:15px;text-align:left}
        #slots :is(b,span){display:block;overflow:hidden;font-size:12px;text-overflow:ellipsis;white-space:nowrap}
        #slots span{color:var(--soft);font-size:11px}
        #slots button:is(:hover,:focus-visible){background:var(--over)}
        #slots .live{border-color:#E7B75C;background:#FFF8EA}
        #slots button[aria-pressed=true]{border-color:var(--blue);background:var(--tint);box-shadow:inset 0 0 0 1px var(--blue)}

        /* Behavior editor */
        dialog{width:min(600px,calc(100vw - 32px));max-width:none;max-height:90vh;padding:0;border:0;border-radius:14px;background:#fff;color:inherit;box-shadow:0 0 0 1px rgb(15 23 42/.1),0 24px 64px -12px rgb(15 23 42/.4)}
        dialog[open]{display:flex;flex-direction:column}
        dialog::backdrop{background:rgb(13 21 32/.3)}
        dialog header{display:flex;flex:none;align-items:baseline;gap:10px;padding:14px 20px 12px;border-bottom:1px solid var(--line);white-space:nowrap}
        dialog header>*{min-width:0;overflow:hidden;text-overflow:ellipsis}
        dialog header .soft{margin-left:auto;font-size:12px}
        dialog footer{display:flex;flex:none;align-items:center;justify-content:flex-end;gap:8px;padding:12px 20px;border-top:1px solid var(--line);background:#F8FAFC}
        #bissue{flex:1}
        #bbody{display:grid;gap:14px;min-height:0;padding:16px 20px 20px}
        .kinds{display:grid;grid-template-columns:repeat(auto-fill,minmax(98px,1fr));gap:6px}
        .kinds button,.days button{height:28px;padding:0;border:1px solid var(--strong);border-radius:7px;background:var(--face);font-size:12px;white-space:nowrap}
        :is(.kinds,.days) button:is(:hover,:focus-visible){background:var(--over)}
        :is(.kinds,.days) button[aria-pressed=true]{border-color:#1B55B0;background:var(--sheen);color:#fff}
        :is(.kinds,.days) button[aria-pressed=true]:is(:hover,:focus-visible){background:var(--dark)}
        .form{display:grid;grid-template-columns:1fr 1fr;align-items:end;gap:10px 12px}
        .form.expression,.form.schedule,.form.none{grid-template-columns:minmax(0,1fr)}
        .field{display:grid;justify-items:start;gap:4px;color:var(--soft);font-size:12px}
        .field>:last-child:not(.switch){width:100%;color:var(--ink)}
        .field .switch{margin:4px 0}
        .field textarea{height:auto;padding:6px 9px;resize:vertical}
        .form>.btn{justify-self:start}
        .rules{display:grid;gap:8px}
        .rule{display:grid;grid-template-columns:minmax(0,1fr) 66px 66px auto;align-items:center;gap:6px;padding:10px;border:1px solid var(--line);border-radius:10px;background:#F8FAFC}
        .days{display:grid;grid-template-columns:repeat(7,28px);gap:3px}
        .days button{height:30px;font-size:11px}
        .rule .btn.tiny{height:30px;border-radius:7px}
        .rule>:last-child{grid-column:2/-1}

        /* Drawer */
        #drawer{position:relative;z-index:3;display:flex;flex-direction:column;height:var(--h);min-height:0;border-top:1px solid var(--strong);background:#fff;transition:height .15s ease-out}
        #drawer.shut{height:41px}
        #drawer.drag{transition:none;user-select:none}
        #grip{position:absolute;z-index:2;left:0;right:0;top:-5px;height:9px;cursor:ns-resize;touch-action:none}
        #grip::after{content:'';position:absolute;left:0;right:0;top:4px;height:2px;transition:background-color .15s}
        #grip:hover::after,#grip:focus-visible::after,.drag #grip::after{background:var(--blue)}
        .tabs{display:flex;flex:none;align-items:center;gap:12px;height:40px;padding:0 16px 0 8px}
        .tabs>div{display:flex;gap:2px}
        .tabs [role=tab]{position:relative;height:28px;padding:0 10px;border:0;border-radius:6px;background:none;color:var(--soft);font-weight:500;white-space:nowrap;transition:background-color .15s,color .15s}
        .tabs [role=tab]:hover,.tabs [role=tab]:focus-visible{background:var(--hover);color:var(--ink)}
        .tabs [role=tab][aria-selected=true]{background:var(--tint);color:var(--deep)}
        #facility{min-width:0;margin-left:auto;overflow:hidden;font-size:12px;text-overflow:ellipsis;white-space:nowrap}
        #fold{flex:none;width:54px;padding:0}
        .decks{position:relative;flex:1;min-height:0;border-top:1px solid var(--line)}
        .decks>*{position:absolute;inset:0}
        #studio{display:grid;grid-template-columns:300px minmax(0,1fr)}
        .presets{border-right:1px solid var(--line)}
        .preset{display:grid;gap:3px;padding:12px 16px;border-bottom:1px solid var(--line)}
        .preset[aria-current]{background:var(--tint)}
        .preset p{font-size:12px;line-height:16px}
        .preset .bar{margin-top:5px;font-size:12px}
        .preset .btn{min-width:86px;margin-left:auto}
        .editor{display:flex;flex-direction:column;min-width:0;min-height:0}
        .editor .bar{flex:none;padding:8px 16px 8px 14px}
        .editor h3{white-space:nowrap}
        #jsonstate{flex:1;min-width:0;overflow:hidden;font-size:12px;text-overflow:ellipsis;white-space:nowrap}
        #json{flex:1;min-height:0;margin:0;padding:8px 14px;border:0;border-top:1px solid var(--line);background:#FBFCFD;font:12px/18px var(--mono);tab-size:2;resize:none;transition:background-color .15s,box-shadow .15s}
        #json:focus{background:#fff;box-shadow:inset 0 0 0 3px rgba(31,95,196,.18)}
        .loading #json{opacity:.6}
        #jsonresult{display:flex;flex:none;flex-direction:column;align-items:flex-start;max-height:40%;padding:7px 14px;overflow-y:auto;border-top:1px solid var(--line);font-size:12px}
        #jsonresult:empty{display:none}
        #jsonresult.ok b{color:#1A7445}
        #jsonresult.warn b{color:var(--warn)}
        #jsonresult.bad b{color:var(--bad)}
        #jsonresult>:not(b){font-family:var(--mono);overflow-wrap:anywhere;text-align:left}
        #jsonresult button{margin:0 -5px;padding:0 5px;border:0;border-radius:4px;background:none;color:var(--blue)}
        #jsonresult button:is(:hover,:focus-visible){background:var(--hover)}

        #faults,#connect{padding:10px 16px 16px}
        #faults .bar{margin-bottom:8px}
        #active{flex:1;min-width:0;overflow:hidden;text-overflow:ellipsis;white-space:nowrap}
        #clear{margin-left:auto}
        #target{display:flex;align-items:center;gap:6px;max-width:260px}
        #targetname{overflow:hidden;text-overflow:ellipsis}
        #targets{position:fixed;inset:auto;width:320px;margin:0;gap:5px;overflow:hidden}
        #targets:not(:popover-open){display:none}
        #targets .search{min-width:0}
        #targetlist{height:min(300px,var(--room));overflow-x:hidden}
        #targetlist .branch{padding:0 10px 0 28px;border-radius:5px}
        #targetnone{padding:6px 10px}
        #targetlist .soft{flex:none}
        #targetlist .state{width:auto;margin-left:auto;color:var(--bad);font-weight:600}
        #targetlist .cursor{background:var(--hover)}
        #targetlist [aria-selected=true]::before{content:'';position:absolute;left:11px;top:9px;width:5px;height:9px;border:solid var(--blue);border-width:0 2px 2px 0;transform:rotate(45deg)}
        .faultgroups{display:grid;grid-template-columns:1fr 2fr 1fr;gap:16px}
        .group{display:flex;flex-direction:column}
        .group h3{margin-bottom:5px;color:var(--soft);font-size:12px}
        .group>div{flex:1;display:grid;gap:8px;grid-auto-rows:1fr}
        .group.two>div{grid-template-columns:1fr 1fr}
        .fault{display:flex;flex-direction:column;padding:8px 11px 9px;border:1px solid var(--strong);border-radius:9px;background:var(--face);box-shadow:var(--lift);text-align:left}
        .fault[aria-pressed=false]:is(:hover:not(:disabled),:focus-visible){background:var(--over)}
        .fault span{margin-top:2px;font-size:12px;line-height:16px}
        .fault[aria-pressed=true]{border-color:var(--red);background:#FDF1F0}
        .fault[aria-pressed=true] b{color:var(--bad)}
        .fault.off{border-color:var(--line);background:#FAFBFC;box-shadow:none;color:#6B788C}
        .fault.off .soft{color:inherit}

        #wire{position:absolute;inset:0}
        #feed .empty{position:absolute;inset:0}
        #wire:focus-visible{background:var(--canvas)}
        #wiretable th,#wiretable td{padding:3px 8px;white-space:nowrap}
        #wiretable th{padding-top:7px}
        #wiretable tr>:first-child{padding-left:16px}
        #wiretable tr>:last-child{padding-right:16px;text-align:right}
        #wiretable tbody tr:nth-child(even){background:#FAFBFD}
        #wiretable td{font-size:12px}
        #wiretable .sum{width:100%;max-width:0;overflow:hidden;text-overflow:ellipsis}
        .rx{font-weight:600}
        .tx{color:var(--soft)}

        #monitor{container:monitor/inline-size;padding:0 16px 16px}
        #monitor>.bar{height:42px;font-size:12px;white-space:nowrap}
        #monitor>.bar span{overflow:hidden;text-overflow:ellipsis}
        #monitor>.bar span::before{content:'·';margin-right:8px}
        #pause{flex:none;width:104px;margin-left:auto}
        .meters{display:grid;grid-template-columns:repeat(auto-fit,minmax(262px,1fr));gap:12px}
        .meter{contain:content;display:flex;flex-direction:column;min-width:0;min-height:216px;overflow:hidden;border:1px solid var(--line);border-radius:8px;background:#fff}
        .meter header{display:flex;align-items:baseline;gap:8px;padding:9px 14px 5px;white-space:nowrap}
        .meter header span{flex:1;min-width:0;overflow:hidden;font-size:12px;text-overflow:ellipsis}
        .meter header b{font-size:22px;line-height:26px;letter-spacing:-.02em}
        .meter dl{padding:0 14px 8px;font-size:12px}
        .meter dl div{display:flex;justify-content:space-between;gap:8px;white-space:nowrap}
        .meter dt{overflow:hidden;color:var(--soft);text-overflow:ellipsis}
        .meter dt[class]::before{content:'';display:inline-block;width:8px;height:8px;margin-right:6px;border-radius:2px;background:var(--dye)}
        .meter dd{font-weight:500}
        .fill{flex:none;height:8px;margin:1px 14px 7px;border-radius:4px;background:linear-gradient(90deg,var(--blue) var(--a,0%),#8FA6C8 0 var(--b,0%),#E6EBF2 0)}
        .dye-blue{--dye:var(--blue)}
        .dye-mid{--dye:#8FA6C8}
        .dye-rest{--dye:#DAE1EA}
        .dye-teal{--dye:var(--teal)}
        .dye-amber{--dye:var(--amber)}
        .meter canvas{display:block;flex:1 1 56px;width:100%;height:56px;min-height:56px}
        .cores{display:grid;grid-template-columns:repeat(var(--n),minmax(0,1fr));gap:4px 3px;padding:0 14px 8px}
        .cores i{position:relative;height:18px;overflow:hidden;border-radius:2px;background:#E6EBF2}
        .cores i::before{content:'';position:absolute;inset:0;background:var(--blue);transform:scaleY(var(--v,0));transform-origin:bottom}
        .cores span{margin-top:-2px;color:var(--soft);font-size:10px;line-height:12px;text-align:center}

        .guide{display:grid;grid-template-columns:repeat(3,minmax(0,1fr));gap:28px}
        .guide header{display:flex;align-items:center;justify-content:space-between;margin-bottom:8px}
        .guide ol{display:grid;gap:7px;list-style:none;counter-reset:n}
        .guide li{position:relative;padding-left:22px;counter-increment:n}
        .guide li::before{content:counter(n);position:absolute;left:0;color:var(--blue);font-weight:600}
        .guide code{display:block;margin-top:3px;padding:4px 8px;border-radius:5px;background:var(--hover);font-family:var(--mono);font-size:12px;overflow-wrap:anywhere;user-select:all}
        .guide p{margin-top:9px;color:var(--soft);font-size:12px;line-height:16px}

        #toast{position:fixed;z-index:20;left:50%;bottom:56px;max-width:calc(100vw - 32px);padding:9px 14px;border-radius:8px;background:var(--slate);color:#fff;box-shadow:0 8px 24px -8px rgb(13 21 32/.5);opacity:0;transform:translate(-50%,8px);transition:opacity .15s,transform .15s;pointer-events:none}
        #toast.show{opacity:1;transform:translate(-50%,0)}
        #toast.bad{background:#8E1D16}
        @media (min-width:900px){.open #toast{left:calc((100% - var(--w))/2);max-width:calc(100vw - var(--w) - 32px)}}
        #scrim{position:fixed;z-index:8;inset:0;background:rgb(13 21 32/.32);opacity:0;visibility:hidden;transition:opacity .15s,visibility .15s}

        @media (max-width:1779px){
          .cells{grid-column:1/-1;grid-row:2;justify-content:flex-start;height:28px;margin-bottom:6px;padding:0 4px}
          .acts{grid-column:4}
        }
        @media (max-width:1179px){
          .cells{flex-wrap:wrap;height:auto}
          .cell{min-height:28px;padding:0 9px}
          .cells{clip-path:inset(0 0 0 5px)}
          .editor .bar{flex-wrap:wrap}
        }
        @container inspector (max-height:470px){#trend{display:none} .trend .bar{padding-bottom:7px}}
        @container inspector (max-width:519px){
          #points th:nth-child(2){width:108px}
          #points th:nth-child(3){width:112px}
          #quick{display:grid;grid-template-columns:repeat(6,1fr);height:auto}
          #quick button{grid-column:span 2;height:26px}
          #quick button:nth-child(-n+2){grid-column:span 3}
          .measure{flex-basis:100%}
          #send,#release{flex:1 1 auto}
          #slots button{height:auto;min-height:38px;padding-block:3px}
          #slots span{white-space:normal}
        }
        @container inspector (max-width:399px){
          #points :is(th,td):nth-child(3){display:none}
          #array .bar{flex-wrap:wrap;gap:0 8px}
          #array .bar .soft{margin-left:0}
          #slots{grid-template-columns:1fr 1fr}
        }
        @container fleet (max-width:1160px){
          .filters{order:3;flex-basis:100%}
        }
        @container fleet (max-width:880px){
          .entry{grid-template-columns:62px minmax(0,1.3fr) minmax(0,1.3fr) minmax(0,1.2fr) minmax(0,.8fr)}
          .c-net,.c-group,.c-phase,.c-cov,.c-traffic{display:none}
        }
        @container fleet (max-width:560px){
          .entry{grid-template-columns:62px minmax(0,1fr) minmax(0,1.2fr)}
          .c-vendor,.c-status,.branch .state,.branch .soft{display:none}
          .filters{flex-wrap:wrap}
          .search{flex:1 1 150px}
          #grid{padding-inline:12px}
          .tools{padding-inline:12px}
        }
        @container monitor (max-width:1090px){.meters{grid-template-columns:1fr 1fr}}
        @container monitor (max-width:560px){.meters{grid-template-columns:minmax(0,1fr)} #monitor>.bar span{display:none}}
        @media (max-width:899px){
          /* The inspector takes the full height, and a click beside it closes it. */
          #inspector{position:fixed;z-index:9;top:0}
          .open #scrim{opacity:1;visibility:visible}
          #facility{display:none}
          #fold{margin-left:auto}
          .tabs{padding-left:4px}
          .tabs>div{min-width:0;overflow-x:auto;scrollbar-width:none}
          #studio{grid-template-columns:minmax(0,1fr);grid-template-rows:auto minmax(0,1fr)}
          .presets{display:flex;border-right:0;border-bottom:1px solid var(--line);overflow-x:auto}
          .preset{flex:none;width:220px;border-bottom:0}
          .preset p{display:none}
          .editor .bar{flex-wrap:wrap}
          #jsonstate{flex:1 1 60%}
          .faultgroups{grid-template-columns:1fr 1fr}
          .group.two{order:3;grid-column:1/-1}
          .guide{grid-template-columns:minmax(0,1fr)}
          #clock,.jumps{flex-wrap:wrap}
          #clock{justify-content:flex-start;gap:8px 12px;height:auto;padding-block:7px 8px}
        }
        @media (max-width:599px){
          .brand{height:44px;padding:0 12px}
          .picker{justify-self:end;grid-column:2/-1;padding-right:12px}
          .menu{left:auto;right:12px}
          .cells{flex-wrap:wrap;height:auto;gap:4px 0;padding:0;clip-path:none}
          .cell{min-height:0;padding:0 12px;box-shadow:none}
          #reopen span{display:none}
          #reopen{width:34px;padding:0;justify-content:center}
          #strip{flex-wrap:wrap;height:auto;padding-block:4px}
          #strip span{margin-right:8px}
          #strip span+span::before{content:none}
          .jumps::before{display:none}
          #clock{padding-inline:12px}
          .jumps .btn{padding:0 6px}
          .tabs [role=tab]{padding:0 7px}
          .tabs>div{mask:linear-gradient(90deg,#000 calc(100% - 20px),transparent)}
          .acts{grid-column:1/-1;grid-row:3;padding:0 12px 8px}
          .acts .btn{flex:1}
          #template{max-width:172px}
          #faults .bar{flex-wrap:wrap}
          #active{order:1;flex-basis:100%;white-space:normal}
          .faultgroups,.group.two>div{grid-template-columns:minmax(0,1fr)}
          .group.two{order:0}
          #wiretable thead{display:none}
          #wiretable tr{display:grid;grid-template-columns:86px 28px minmax(0,1fr) auto;padding:6px}
          #wiretable tr>td{padding:1px 6px!important;text-align:left!important}
          #wiretable td:nth-child(5){grid-column:1/4}
          #wiretable tr>:last-child,#wiretable tr>:nth-child(4){text-align:right!important}
          #wiretable .sum{order:9;grid-column:1/-1;width:auto;max-width:none;white-space:normal}
          #inspector{border-radius:0}
          #edge{display:none}
        }
        @media (prefers-reduced-motion:reduce){*,*::before,*::after{animation:none!important;transition-duration:.01ms!important}}
        @media (prefers-contrast:more),(forced-colors:active){:focus-visible{outline:2px solid;outline-offset:1px}}
        """;
}
