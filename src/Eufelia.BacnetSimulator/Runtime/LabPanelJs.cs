namespace Eufelia.FieldNode.Runtime;

internal static class LabPanelJs
{
    public const string Text = """
        'use strict';
        const $=id=>document.getElementById(id), root=document.body, all=(q,n=document)=>[...n.querySelectorAll(q)];
        const make=(tag,cls,...kids)=>{const n=document.createElement(tag); if(cls)n.className=cls; n.append(...kids); return n};
        const button=(cls,text,click)=>{const b=make('button',cls,text); b.type='button'; b.onclick=click; return b};
        // A text node that is already there gets the new text, so a refresh makes no nodes.
        const put=(n,text)=>{text=String(text); const t=n.firstChild, own=t?.nodeType===3&&t===n.lastChild, changed=(own?t.data:n.textContent)!==text; if(changed)own?t.data=text:n.textContent=text; return changed};
        const calm=matchMedia('(prefers-reduced-motion:reduce)');
        const flash=(n,frames,options)=>calm.matches?null:n.animate(frames,options);
        const keep=(key,value)=>{try{const name=key.startsWith('fieldnode.')?key:'eufelia.fieldnode.'+key; if(value===undefined)return localStorage.getItem(name); localStorage.setItem(name,value)}catch{return null}};
        const plural=(n,one)=>n.toLocaleString('en')+' '+one+(n===1?'':'s');

        // ASHRAE vendor numbers: short name, and the system group for hosts that do not send one.
        const VENDORS={
          7:['Siemens','Airside'], 5:['Johnson Controls','Zones'], 24:['Automated Logic','Zones'], 364:['Distech Controls','Airside'],
          8:['Delta Controls','Plant'], 17:['Honeywell','Zones'], 423:['Belimo','Metering'], 10:['Schneider Electric','Zones']
        };
        const CATEGORY={'Plant Router':'Plant','Energy Valve':'Metering',AHU:'Airside'};
        const GROUPS=['All','Plant','Airside','Zones','Metering','Routing','Faulted'];
        // Three main readings of each lab controller: label, point, unit. The first one feeds the trend.
        const vav=(zone,damper,flow,unit='L/s')=>[['Zone',zone,'°C'],['Damper',damper,'%'],['Airflow',flow,unit]];
        const READINGS={
          7:[['Supply air','AHU01.SUP.TMP','°C'],['Cooling valve','AHU01.CLG.POS','%'],['Fan speed','AHU01.SF.FBK','%']],
          5:vav('ZN-T','DPR-POS','SA-F'), 24:vav('zone_temp','damper_pos','airflow'), 17:vav('SpaceTemp','DamperPos','FlowCFM','cfm'),
          364:[['Zone','SpaceTemp','°C'],['Cooling valve','ChwValveCmd','%'],['CO₂','Co2Level','ppm']],
          8:[['Chilled water','CHWS-Temp','°C'],['Pump speed','CHWP-Speed','%'],['Chiller load','Chiller-Capacity','%']],
          'DAC-606':vav('ZoneTemp','DamperPos','AirFlow'),
          423:[['Delta T','DeltaT','K'],['Valve open','RelPos','%'],['Power','PowerKw','kW']],
          10:[['Zone','RoomTemp','°C'],['Damper','DamperPos','%'],['CO₂','CO2Conc','ppm']]
        };
        const FAULTS=[
          ['Mechanical',[
            ['stuck-damper','Stuck damper','The linkage jams and position feedback stays at 8%.','Compare the damper command with its position in YABE.'],
            ['low-delta-t','Low delta T','A fouled coil makes return water almost as cold as supply.','Watch DeltaT and PowerKw fall on the Belimo valve.']]],
          ['Control',[
            ['fighting-coils','Fighting coils','Heating and cooling run at the same time.','Read both valve commands on one controller. Both stay above 0%.'],
            ['override-locked','Locked override','Something writes 85% at priority 8 again and again.','Read Priority_Array on Analog Output 1. Slot 8 comes back after a release.'],
            ['out-of-service-frozen','Frozen input','The main sensor is out of service and its reading stops.','Check Out_Of_Service and the status flags on the frozen sensor.'],
            ['sensor-drift','Sensor drift','The main sensor climbs up to 6 °C too high.','Watch the trend rise while the other temperatures stay normal.']]],
          ['Network',[
            ['malformed-reply','Malformed reply','Replies lose their last byte, only for programs on the simulator itself.','Compare the BVLC length with the packet size in Wireshark.'],
            ['slow-controller','Slow controller','Every reply arrives 800 ms late.','Compare response times in Wireshark.']]]
        ];
        const faultName=Object.fromEntries(FAULTS.flatMap(([,list])=>list.map(f=>[f[0],f[1]])));
        // The host replaces these built-in presets when it responds.
        let presets=[
          {id:'lab-10-vendors',name:'10-Vendor Lab',description:'One controller of each vendor in the training lab.',deviceCount:10},
          {id:'office-3floor-50',name:'3-Floor Office',description:'Central plant, air handlers and zones on three floors.',deviceCount:50},
          {id:'campus-250',name:'Campus Scale',description:'Several buildings behind BACnet routers.',deviceCount:250}
        ];
        // Each kind: label, then its fields as key, label, start value and type (number when missing).
        const KINDS={
          constant:['Constant',['value','Value','now']],
          schedule:['Schedule'],
          sine:['Sine',['base','Middle','now'],['amplitude','Amplitude',2],['periodSeconds','Period, seconds',3600],['phaseSeconds','Phase, seconds',0]],
          diurnal:['Diurnal',['min','Lowest',18],['max','Highest',26],['peakHour','Peak hour, 0 to 24',15],['noiseAmp','Noise',0]],
          pid:['PID',['pvRef','Process value point','main','ref'],['spRef','Setpoint point','setpoint','ref'],['kp','Kp',8],['ki','Ki',.2],['kd','Kd',0],['outMin','Output minimum',0],['outMax','Output maximum',100],['reverseActing','Reverse acting',false,'switch']],
          expression:['Expression',['expression','Expression','','code']],
          randomWalk:['Random walk',['base','Middle','now'],['step','Step',.1],['min','Lowest',0],['max','Highest',100]],
          ramp:['Ramp',['start','Start','now'],['end','End',100],['durationSeconds','Duration, seconds',600],['loop','Repeat',false,'switch']],
          thermalZone:['Thermal zone',['outdoorRef','Outdoor temperature','','ref'],['supplyRef','Supply air temperature','','ref'],['damperRef','Damper position','','ref'],['occupancyRef','Occupancy (optional)','','optional'],['solarGainKw','Solar gain, kW',1.5],['thermalMass','Thermal mass',10],['baseLoadKw','Base load, kW',.5],['zoneOffsetC','Zone offset, °C',0]]
        };
        const UNITS={degreescelsius:'°C',percent:'%',percentrelativehumidity:'%RH',kilowatts:'kW',kilowatthours:'kWh',literspersecond:'L/s',pascals:'Pa',nounits:''};
        const SHORT={AnalogInput:'AI',AnalogOutput:'AO',AnalogValue:'AV',BinaryInput:'BI',BinaryOutput:'BO',BinaryValue:'BV',MultiStateInput:'MSI',MultiStateOutput:'MSO',MultiStateValue:'MSV',TrendLog:'TL',Schedule:'SCH',Loop:'LP',Program:'PRG'};
        const DAYS=['Sun','Mon','Tue','Wed','Thu','Fri','Sat'];
        // ASHRAE 135 names 1, 2, 5, 6 and 8 and leaves the others to the site. The simulation itself uses 16.
        const PRIORITY={1:'Manual Life Safety',2:'Auto Life Safety',5:'Critical Equip',6:'Min On/Off',8:'Manual Operator',10:'Control',16:'Lowest'};
        const SLOT={1:'Life Safety',8:'Operator',16:'Default'};

        const number=(v,digits)=>v==null||!Number.isFinite(+v)?'--':(+v).toFixed(digits??(Number.isInteger(+v)?0:Math.abs(v)>=100?0:1));
        const withUnit=(v,u)=>number(v)+(u?(u[0]==='%'?'':' ')+u:'');
        const shown=(p,u)=>withUnit(p.value,u)+(p.stateText?' · '+p.stateText[p.value-1]:'');
        const mib=bytes=>Math.round(bytes/1048576);
        const span=s=>s>=86400?Math.floor(s/86400)+'d '+Math.floor(s/3600)%24+'h':Math.floor(s/3600)+'h '+Math.floor(s/60)%60+'m';
        const on=f=>f&&f!=='none'?f:null;
        const unit=p=>{const u=p.units??''; return UNITS[u.toLowerCase()]??u};
        const words=key=>{const t=key.split('.').pop().replace(/[_-]+/g,' ').replace(/([a-z\d])(?=[A-Z])/g,'$1 ').trim(); return /^[A-Z\d ]+$/.test(t)?t:t[0].toUpperCase()+t.slice(1).toLowerCase()};
        const isFault=p=>p.key.startsWith('Fault.');

        let legacy=false, online=false, busy=0, revision=0, fault=null, signature='', lastPoll=0, lastSample=-1e4, lastTraffic=null, lastSeq=null, timer;
        let devices=[], byId=new Map(), routers=new Set(), health=null, clock=null, template=null, selected=Number(keep('fieldnode.inspector.openDeviceId'))||null;
        // Before the first paint, so a reload shows the open inspector without a slide.
        root.classList.toggle('open',keep('fieldnode.inspector.open')==='true');
        let group=GROUPS.includes(keep('group'))?keep('group'):'All', query='', view='grid', sort={by:keep('sort')||'id',down:keep('down')==='true'};
        const facts=new Map(), trends=new Map(), rates=[];

        async function request(path,body,method=body===undefined?'GET':'POST',wait=5000,headers){
          const r=await fetch('/api/'+path,{method,signal:AbortSignal.timeout(wait),...(body!==undefined&&{headers:{'Content-Type':'application/json',...headers},body:typeof body==='string'?body:JSON.stringify(body)})});
          if(!r.ok){
            const reply=await r.json().catch(()=>({})), list=reply.errors?.length?reply.errors.map(String):[reply.error||'HTTP '+r.status];
            throw Object.assign(Error(list.join(' ')),{status:r.status,list,code:reply.code,retryAfter:r.headers.get('Retry-After')});
          }
          return r;
        }
        const call=async(...args)=>(await request(...args)).json();
        const reason=e=>!e.status?'No answer. Check the connection.':e.status===404?'This simulator version does not support it.':'Not accepted: '+(/^\w+$/.test(e.message)?words(e.message):e.message);
        let toastTimer;
        function toast(text,bad){
          put($('toast'),text); $('toast').className='show'+(bad?' bad':'');
          clearTimeout(toastTimer); toastTimer=setTimeout(()=>$('toast').className=bad?'bad':'',bad?6000:3200);
        }

        // Older hosts have no snapshot. Their two routes give the same shape with fewer facts.
        async function load(){
          if(!legacy)try{return await call('snapshot')}catch(e){if(e.status!==404)throw e; legacy=true}
          const [health,reply]=await Promise.all([call('health'),call('controllers')]);
          const many=reply.controllers.length>3; let mac=0, child=10;
          return{health,controllers:reply.controllers.map(c=>{
            const routed=c.model==='DAC-606', local=!many||c.vendor===8;
            return{...c,network:routed?3001:local?null:3000,mac:routed?++child:local?null:++mac,
              points:Object.entries(c.points).map(([key,value])=>({key,value}))};
          })};
        }

        // Facts that do not change between two polls are worked out once for each controller.
        function describe(c,points){
          const known=VENDORS[c.vendor]||[], vendor=known[0]||c.vendorName||'Vendor '+c.vendor;
          const names=new Set(points.map(p=>p.key)), wanted=(READINGS[c.model]||READINGS[c.vendor]||[]).filter(r=>names.has(r[1]));
          const score=p=>(p.objectType==='AnalogInput'?2:0)+(/te?mp|zone|flow|power|kw|delta|co2/i.test(p.key)?2:0)+(unit(p)==='%'?1:0)-(/sp$|set.?p|setpoint|outdoor|oat/i.test(p.key)?4:0);
          const guess=()=>points.filter(p=>!isFault(p)&&!/^(Binary|Multi|Trend|Schedule)/.test(p.objectType||'')).map(p=>[score(p),p]).sort((a,b)=>b[0]-a[0]).slice(0,3).map(([,p])=>[words(p.key),p.key,unit(p)]);
          const title=c.name.replace(/^Simulated /,''), net=c.network, system=GROUPS.includes(c.systemGroup)?c.systemGroup:CATEGORY[c.category]||(c.category?'Zones':known[1]||'Zones');
          return{title,vendor,vendorId:c.vendor,system,readings:wanted.length>1?wanted:guess(),
            sub:vendor+' · '+(title.includes(c.model)?system:c.model),
            mstp:net===3001||/ms.?tp/i.test(c.category||''), place:net==null?'On the adapter':'Net '+net+' · MAC '+c.mac,
            text:[c.name,'#'+c.id,vendor,c.vendorName,c.model,system,c.location,net==null?'local':'net '+net+' network '+net+' mac '+c.mac].join(' ').toLowerCase()};
        }
        function tidy(c){
          const points=c.points||[], sig=[c.name,c.model,c.network,c.mac,c.systemGroup,c.location,points.length].join('|');
          let f=facts.get(c.id); if(f?.sig!==sig)facts.set(c.id,f={sig,...describe(c,points)});
          const values=new Map(points.map(p=>[p.key,p])), own=on(c.activeFault??(fault&&values.get('Fault.'+fault)?.value===1?fault:null));
          let forced=0, out=0; for(const p of points){if(p.overridden)forced++; if(p.outOfService)out++}
          return{...c,...f,points,values,fault:own,main:values.get(f.readings[0]?.[1]),count:(c.rxCount??0)+(c.txCount??0),
            state:own?['bad',faultName[own]||own]:forced?['warn',plural(forced,'override')]:out?['warn',out+' out of service']:['ok','Online']};
        }
        const inGroup=(c,g)=>g==='All'||(g==='Faulted'?!!c.fault:c.system===g||g==='Routing'&&routers.has(c.id));
        function matches(){
          const terms=query.toLowerCase().split(/\s+/).filter(Boolean);
          return devices.filter(c=>inGroup(c,group)&&terms.every(t=>c.text.includes(t)));
        }
        const series=(list,lo,hi,height,count,pad=3)=>list.map((v,i)=>
          (i?'L':'M')+((count-list.length+i)*100/(count-1)).toFixed(2)+' '+(height-pad-(v-lo)/(hi-lo||1)*(height-2*pad)).toFixed(2)).join('');
        function scale(t){let lo=Math.min(...t), hi=Math.max(...t); if(hi-lo<1){const mid=(hi+lo)/2; lo=mid-.5; hi=mid+.5} return[lo,hi]}
        const edges=n=>{n.classList.toggle('up',n.scrollTop>2); n.classList.toggle('dn',n.scrollTop+n.clientHeight<n.scrollHeight-2)};

        // A list that keeps only the rows on screen in the page, so 1,000 controllers cost the same as 30.
        function virtual(box,height,create,fill,act){
          const body=box.querySelector('.rows'), pool=[];
          const list={rows:[],cursor:null,draw(){
            if(box.hidden)return;
            body.style.height=list.rows.length*height+'px';
            const size=Math.ceil(box.clientHeight/height)+4, first=Math.max(0,Math.floor(box.scrollTop/height)-2);
            while(pool.length<size){const n=create(); n.onclick=()=>{list.cursor=n.item.key; act(n.item,'click')}; pool.push(n); body.append(n)}
            while(pool.length>size)pool.pop().remove();
            for(let i=first;i<first+size;i++){
              const n=pool[i%size], item=n.item=list.rows[i]; n.hidden=!item; if(!item)continue;
              n.style.transform='translateY('+i*height+'px)'; n.id=box.id+'-'+item.key; n.classList.toggle('odd',i%2===1); n.classList.toggle('cursor',item.key===list.cursor);
              n.setAttribute('aria-selected',item.c?.id===selected); fill(n,item);
            }
            if(list.cursor)box.setAttribute('aria-activedescendant',box.id+'-'+list.cursor);
            edges(box);
          }};
          box.addEventListener('scroll',list.draw,{passive:true}); new ResizeObserver(list.draw).observe(box);
          box.addEventListener('keydown',e=>{if(e.target===box)list.key(e)});
          list.key=e=>{
            const at=list.rows.findIndex(r=>r.key===list.cursor), page=Math.floor(box.clientHeight/height)-2;
            const to={ArrowDown:at+1,ArrowUp:at-1,PageDown:at+page,PageUp:at-page,Home:0,End:1e9}[e.key];
            if(to===undefined){const item=list.rows[at]; if(item&&['Enter',' ','ArrowLeft','ArrowRight'].includes(e.key)){e.preventDefault(); act(item,e.key)} return}
            e.preventDefault(); const next=Math.max(0,Math.min(list.rows.length-1,to)), item=list.rows[next]; if(!item)return;
            list.cursor=item.key; const top=next*height, head=body.offsetTop;
            // The row stays clear of the 20 px fade.
            if(top-20<box.scrollTop)box.scrollTop=top-20; else if(top+height+head+20>box.scrollTop+box.clientHeight)box.scrollTop=top+height+head+20-box.clientHeight;
            if(item.c)select(item.c.id); list.draw();
          };
          return list;
        }
        const setState=(dot,c)=>{dot.className='dot '+c.state[0]; dot.title=c.state[1]};
        const beat=(dot,c)=>{if(dot.of===c.id&&c.count>dot.count)flash(dot,[{boxShadow:'0 0 0 3px rgb(31 95 196/.28)'},{boxShadow:'0 0 0 3px transparent'}],{duration:600}); dot.of=c.id; dot.count=c.count};

        // Fleet Table. Each column: key, heading, text, sort value.
        const mainText=c=>c.main?c.readings[0][0]+' '+withUnit(c.main.value,c.readings[0][2]):'--';
        const COLUMNS=[
          ['id','Device ID',c=>c.id,c=>c.id],['name','Name',c=>c.title],['vendor','Vendor / Model',c=>c.vendor+' · '+c.model],
          ['net','Net / MAC',c=>c.network==null?'local':c.network+' / '+c.mac,c=>(c.network??0)*1e3+(c.mac??0)],['group','Group',c=>c.system],['phase','Phase',c=>c.activePhase||'--'],
          ['main','Key value',mainText,c=>c.main?.value??-Infinity],['cov','COV',c=>c.covCount??'--',c=>c.covCount??-1],
          ['traffic','RX / TX',c=>c.rxCount==null?'--':c.rxCount+' / '+c.txCount,c=>c.count],['status','Status',c=>c.state[1],c=>({bad:'0',warn:'1',ok:'2'})[c.state[0]]+c.state[1]]
        ];
        const table=virtual($('table'),32,()=>{
          const n=make('div','entry',...COLUMNS.map(([key])=>{const s=make('span','c-'+key); s.setAttribute('role','gridcell'); return s}));
          n.dot=make('i','dot'); n.text=make('span'); n.children[0].append(n.dot,n.text); n.setAttribute('role','row'); return n;
        },(n,{c})=>{
          setState(n.dot,c); beat(n.dot,c); put(n.text,c.id); n.classList.toggle('alert',c.state[0]!=='ok');
          COLUMNS.forEach(([key,,text],i)=>{if(i&&put(n.children[i],text(c)))n.children[i].title=n.children[i].textContent});
        },(item,how)=>{if(how!=='ArrowLeft'&&how!=='ArrowRight')select(item.c.id,true)});
        for(const [key,label] of COLUMNS){
          const h=make('span','c-'+key,button('',label,()=>{sort={by:key,down:sort.by===key&&!sort.down}; keep('sort',key); keep('down',sort.down); $('table').scrollTop=0; showFleet()}));
          h.setAttribute('role','columnheader'); h.dataset.key=key; $('columns').append(h);
        }
        function sorted(list){
          const [,,text,by=text]=COLUMNS.find(c=>c[0]===sort.by)||COLUMNS[0], way=sort.down?-1:1;
          return list.map(c=>[by(c),c]).sort(([a,x],[b,y])=>way*(typeof a==='number'?a-b:order.compare(a,b))||x.id-y.id).map(([,c])=>c);
        }
        const order=new Intl.Collator('en',{numeric:true});

        // Network Tree. The rows follow the router each controller reports as its parent.
        const folded=new Set();
        const tree=virtual($('tree'),30,()=>{
          const n=make('div','branch'); n.innerHTML='<span class="pad"></span><svg class="chev" viewBox="0 0 24 24" aria-hidden="true"><path d="m9 18 6-6-6-6"/></svg><i class="dot"></i><b></b><span class="soft"></span><span class="val"></span><span class="state"></span>';
          [n.pad,n.chev,n.dot,n.name,n.info,n.value,n.state]=n.children; n.setAttribute('role','treeitem'); return n;
        },(n,r)=>{
          n.pad.style.width=r.depth*22+'px'; n.setAttribute('aria-level',r.depth+1); n.chev.style.visibility=r.kids?'':'hidden'; n.chev.classList.toggle('down',!!r.open);
          if(r.kids)n.setAttribute('aria-expanded',r.open); else n.removeAttribute('aria-expanded');
          n.dot.style.display=r.c?'':'none'; n.classList.toggle('net',!r.c); n.classList.toggle('alert',!!r.c&&r.c.state[0]!=='ok');
          if(r.c){setState(n.dot,r.c); beat(n.dot,r.c)}
          put(n.name,r.name); put(n.info,r.info); put(n.value,r.c?mainText(r.c):''); put(n.state,r.c?r.c.state[0]==='ok'?r.c.activePhase||'':r.c.state[1]:r.bad?r.bad+' faulted':'');
        },(r,how)=>{
          const flip=r.kids&&(how==='ArrowLeft'?r.open:how==='ArrowRight'?!r.open:!r.c||how==='fold');
          if(flip){r.open?folded.add(r.key):folded.delete(r.key); showFleet()} else if(r.c&&how[0]!=='A')select(r.c.id,true);
        });
        $('tree').addEventListener('click',e=>{const row=e.target.closest('.branch'); if(row?.item?.c&&row.item.kids&&e.target.closest('.chev')){e.stopPropagation(); const r=row.item; r.open?folded.add(r.key):folded.delete(r.key); showFleet()}},true);
        const netName=(id,mstp)=>mstp?'RS-485 Net '+id:id===3000?'BACnet/IP Network 3000':'Network '+id;
        function treeRows(list){
          const hits=new Set(list.map(c=>c.id)), nets=new Map(), seen=new Set(), filtering=list.length<devices.length;
          for(const c of devices)if(c.network!=null){
            let n=nets.get(c.network); if(!n)nets.set(c.network,n={id:c.network,mstp:c.mstp,parent:c.parentRouterId,list:[]});
            n.list.push(c);
          }
          const open=key=>filtering||!folded.has(key);
          const device=(c,depth)=>{
            const kids=[...nets.values()].filter(n=>n.parent===c.id&&!seen.has(n)).flatMap(n=>net(n,depth+1)), key='d'+c.id;
            return kids.length||hits.has(c.id)?[{key,c,depth,kids:kids.length>0,open:open(key),name:(kids.length?'Router ':'')+'#'+c.id+' '+c.title,info:c.vendor+(c.network==null?'':' · MAC '+c.mac)},...open(key)?kids:[]]:[];
          };
          const net=(n,depth)=>{
            seen.add(n); const kids=n.list.flatMap(c=>routers.has(c.id)?device(c,depth+1):hits.has(c.id)?[{key:'d'+c.id,c,depth:depth+1,name:'#'+c.id+' '+c.title,info:c.vendor+' · MAC '+c.mac}]:[]), key='n'+n.id;
            return kids.length?[{key,depth,kids:true,open:open(key),name:netName(n.id,n.mstp),info:plural(n.list.length,'controller'),bad:n.list.filter(c=>c.fault).length},...open(key)?kids:[]]:[];
          };
          const rows=[...nets.values()].filter(n=>n.parent==null||!byId.has(n.parent)).flatMap(n=>net(n,1));
          rows.push(...devices.filter(c=>c.network==null).flatMap(c=>device(c,1)));
          // Networks whose routers point at each other are still listed.
          for(const n of nets.values())if(!seen.has(n))rows.push(...net(n,1));
          return[{key:'a',depth:0,kids:rows.length>0,open:open('a'),name:'Adapter '+(health?.ip||'not connected'),info:[health?.adapter,health&&'UDP '+health.udpPort].filter(Boolean).join(' · ')},...open('a')?rows:[]];
        }

        // Clean Grid. One tile for each controller, in one section for each network.
        const tiles=new Map(), sections=[];
        function buildGrid(){
          near.disconnect(); tiles.clear(); sections.length=0; const nets=new Map(), alone=devices.filter(c=>c.network==null).length===1;
          for(const c of devices){
            // A single router sits with the MS/TP network it serves. The heading names it.
            const own=alone&&c.network==null&&devices.find(d=>d.parentRouterId===c.id&&d.mstp), key=own?own.network:c.network??-1;
            if(!nets.has(key))nets.set(key,[]); nets.get(key).push(c);
          }
          $('grid').replaceChildren(...[...nets].sort((a,b)=>a[0]-b[0]).map(([id,list])=>{
            const mstp=list.some(c=>c.mstp), via=byId.get(list.find(c=>c.network===id)?.parentRouterId);
            const count=make('span','soft'), box=make('div','tiles',...list.map(tile));
            const n=make('section','net',make('div','bar',make('h3','',id<0?'BACnet/IP on the adapter':id===3000?'BACnet/IP Network 3000':(mstp?'Routed MS/TP Network ':'Routed Network ')+id),make('span','soft',via&&id!==3000?'through router #'+via.id:''),count),box);
            sections.push({n,count,list}); return n;
          }));
          for(const [id,t] of tiles){t.b.id='tile-'+id; near.observe(t.b)}
        }
        // Only tiles on or near the screen are kept up to date.
        const near=new IntersectionObserver(list=>{for(const e of list){const id=+e.target.id.slice(5), t=tiles.get(id), c=byId.get(id); if(t){t.near=e.isIntersecting; if(t.near&&c)paint(t,c)}}},{root:$('grid'),rootMargin:'400px'});
        function tile(c){
          const dot=make('i','dot'), foot=make('span'), phase=make('span'), values=c.readings.map(()=>make('b'));
          const box=make('span'); box.innerHTML='<svg viewBox="0 0 100 24" preserveAspectRatio="none" aria-hidden="true"><path class="area"/><path class="line"/></svg>'; const svg=box.firstChild;
          const b=button('tile','',()=>select(c.id,true)), name=make('b','name',c.title), sub=make('span','sub',c.sub); name.title=c.name; sub.title=c.vendor+' · '+c.model;
          b.append(make('span','top',dot,name,make('span','id','#'+c.id)),sub,
            ...c.readings.map((r,i)=>{const k=make('span',i?'kv':'kv first',make('span','',r[0]),values[i]); k.title=r[1]; return k}),make('span','foot',foot,phase),svg);
          tiles.set(c.id,{b,dot,foot,phase,values,area:svg.firstChild,line:svg.lastChild}); return b;
        }
        function showGrid(list){
          const hits=new Set(list.map(c=>c.id));
          for(const s of sections){
            const shown=s.list.filter(c=>hits.has(c.id)).length; s.n.hidden=!shown;
            put(s.count,shown===s.list.length?plural(shown,'controller'):shown+' of '+s.list.length);
          }
          for(const c of devices){
            const t=tiles.get(c.id), show=hits.has(c.id); if(t.b.hidden===show)t.b.hidden=!show;
            if(show&&t.near)paint(t,c);
          }
          edges($('grid'));
        }
        function paint(t,c){
          setState(t.dot,c); beat(t.dot,c); t.b.setAttribute('aria-pressed',c.id===selected); t.b.dataset.state=c.state[0];
          c.readings.forEach((r,i)=>put(t.values[i],withUnit(c.values.get(r[1])?.value,r[2])));
          put(t.foot,c.state[0]==='ok'?c.network==null?routers.has(c.id)?'Router':'On the adapter':'MAC '+c.mac:c.state[1]); put(t.phase,c.activePhase||'');
          const past=trends.get(c.id)||[]; if(past.length<2)return;
          const d=series(past,...scale(past),24,past.length,3); t.line.setAttribute('d',d); t.area.setAttribute('d',d+'L100 24L0 24Z');
        }
        function showFleet(){
          const list=matches();
          for(const b of $('groups').children){const n=devices.filter(c=>inGroup(c,b.value)).length; put(b.lastChild,n.toLocaleString('en')); b.setAttribute('aria-pressed',b.value===group); b.classList.toggle('alert',b.value==='Faulted'&&n>0)}
          for(const b of $('views').children)b.setAttribute('aria-pressed',b.value===view);
          for(const id of ['grid','table','tree'])$(id).hidden=id!==view||!list.length;
          $('none').hidden=!!list.length;
          if(!list.length)put($('nonetext'),oversized?'The snapshot is too large. Choose a smaller preset from the template menu.':!online?'No answer from the simulator. This page tries again every two seconds.':!devices.length?'This template has no controllers.':group==='Faulted'&&!query?'No controller has a fault. Start one in Fault Lab.':'No controller matches this search and group.');
          $('reset').hidden=group==='All'&&!query;
          if(view==='grid')showGrid(list);
          if(view==='table'){
            table.rows=sorted(list).map(c=>({key:'d'+c.id,c})); table.draw();
            for(const h of $('columns').children)h.setAttribute('aria-sort',h.dataset.key===sort.by?sort.down?'descending':'ascending':'none');
          }
          if(view==='tree'){tree.rows=treeRows(list); tree.draw()}
        }
        // Small sites open as a grid and large ones as a table. A choice is kept for each size.
        const viewKey=()=>devices.length>25?'view.large':'view.small';
        function pickView(){const v=keep(viewKey()); view=['table','grid','tree'].includes(v)?v:devices.length>25?'table':'grid'}
        for(const g of GROUPS){const b=button('',g+' ',()=>{group=g; keep('group',g); showFleet()}); b.value=g; b.append(make('span','','0')); $('groups').append(b)}
        for(const b of $('views').children)b.onclick=()=>{view=b.value; keep(viewKey(),view); showFleet(); if(view!=='grid'){const list=view==='table'?table:tree; list.cursor='d'+selected; list.draw()} flash($(view),[{opacity:0},{}],{duration:150})};
        $('search').oninput=()=>{query=$('search').value; $('table').scrollTop=$('tree').scrollTop=0; showFleet()};
        $('search').onkeydown=e=>{if(e.key==='Escape'&&query){e.stopPropagation(); $('search').value=query=''; showFleet()}};
        $('reset').onclick=()=>{$('search').value=query=''; group='All'; keep('group',group); showFleet(); $('search').focus()};

        function showHealth(h,metrics){
          put($('adapter'),h.adapter||'Network'); put($('ip'),h.online?(h.ip||'')+':'+h.udpPort:'No network'); root.classList.toggle('down',!h.online);
          $('netcell').title='Host '+(h.hostname||'unknown')+', running for '+span(h.uptimeSeconds);
          const hot=h.cpuTempC, total=h.totalRamBytes; put($('tempname'),/pi/i.test(h.hostname||'')?'Pi':'CPU');
          put($('temp'),hot!=null?Math.round(hot)+'°C':'N/A'); $('tempcell').title=hot!=null?'Processor temperature':'This host does not report a temperature';
          put($('ram'),mib(h.rssBytes)+(total?'/'+mib(total):'')+' MiB');
          $('ramcell').title=(h.availRamBytes!=null?mib(h.availRamBytes)+' MiB free on this host. ':'')+'Managed heap '+number(h.managedBytes/1048576,1)+' MiB';
          $('tickcell').hidden=metrics?.tickMs==null;
          if(metrics?.tickMs!=null){
            put($('tick'),number(metrics.tickMs,1)+' ms'); $('tickcell').classList.toggle('slow',metrics.targetTickMs>0&&metrics.tickMs>metrics.targetTickMs);
            $('tickcell').title='Time to simulate one step'+(metrics.targetTickMs?', of '+metrics.targetTickMs+' ms available':'')+(metrics.parallelWorkers?'. '+plural(metrics.parallelWorkers,'worker'):'');
          }
          put($('rx'),h.rx.toLocaleString('en')); put($('tx'),h.tx.toLocaleString('en'));
          const now=performance.now();
          if(lastTraffic&&h.rx>=lastTraffic.rx){
            const s=(now-lastTraffic.now)/1000; rates.push([(h.rx-lastTraffic.rx)/s,(h.tx-lastTraffic.tx)/s]); if(rates.length>30)rates.shift();
          }
          lastTraffic={rx:h.rx,tx:h.tx,now};
          // The snapshot has one count for each of the last 60 seconds. Older hosts get two-second averages.
          const lines=h.rxHistory?[h.rxHistory,h.txHistory]:[0,1].map(i=>rates.map(r=>r[i])), top=Math.max(1,...lines.flat()), slots=h.rxHistory?60:30;
          $('sparkrx').setAttribute('d',series(lines[0],0,top,28,slots)); $('sparktx').setAttribute('d',series(lines[1],0,top,28,slots));
          const r=rates.at(-1); $('trafficcell').title=r?'RX '+number(r[0],1)+' and TX '+number(r[1],1)+' packets per second. Peak '+number(top,1)+' in 60 seconds':'';
          const points=metrics?.pointsTotal??template?.pointCount??devices.reduce((n,c)=>n+c.points.length,0);
          put($('facility'),[h.hostname,plural(devices.length,'controller'),plural(points,'point'),metrics?.covSubscriptions!=null&&plural(metrics.covSubscriptions,'COV subscription'),'up '+span(h.uptimeSeconds)].filter(Boolean).join(' · '));
          takeBasic(h);
          for(const n of all('[data-net]'))put(n,h.broadcast?'the LAN of '+h.ip:'the same LAN as this simulator');
          for(const n of all('[data-port]'))put(n,h.udpPort);
          for(const n of all('[data-address]'))put(n,h.ip?h.ip+':'+h.udpPort:'the simulator address');
          put($('statuscmd'),'curl '+location.origin+'/api/status');
          put($('devicescmd'),'curl '+location.origin+'/api/devices');
          put($('streamcmd'),'curl -N '+location.origin+'/api/telemetry/stream');
        }

        // Simulated clock. The page moves it between two polls, so 60x looks like 60x.
        const NEEDS_CLOCK='This simulator version runs in real time only.';
        let clockAt=0, clockBusy=false;
        function setClock(c){
          clock=c?.simTimeIso?c:null; clockAt=performance.now();
          const speed=!clock?1:clock.paused?0:clock.speedMultiplier;
          for(const b of [...$('speeds').children,...$('jumps').children]){b.disabled=!clock||clockBusy; b.title=clock?'':NEEDS_CLOCK}
          for(const b of $('speeds').children)b.setAttribute('aria-pressed',+b.value===speed);
          drawClock();
        }
        function drawClock(){
          if(!online||document.hidden)return;
          if(!clock){const now=new Date(); put($('simtime'),DAYS[now.getDay()]+' '+now.toTimeString().slice(0,5)); put($('simphase'),'Real time'); return}
          // Read the written time as it is. The time zone of this browser must not move it.
          const [,y,mo,d,h,mi,s]=(clock.simTimeIso.match(/(\d+)-(\d+)-(\d+)T(\d+):(\d+):?(\d+)?/)||[]).map(Number);
          const start=Date.UTC(y,mo-1,d,h,mi,s||0), run=clock.paused?0:(performance.now()-clockAt)*clock.speedMultiplier, now=new Date(start+run);
          const day=clock.dayOfWeek==null?now.getUTCDay():(clock.dayOfWeek+Math.floor((start+run)/864e5)-Math.floor(start/864e5))%7;
          put($('simtime'),isNaN(now)?'--':DAYS[day]+' '+now.toISOString().slice(11,16));
          put($('simphase'),clock.activeSchedulePhase||(clock.paused?'Paused':'Running'));
        }
        async function changeClock(body,text){
          clockBusy=true; revision++; for(const b of [...$('speeds').children,...$('jumps').children])b.disabled=true;
          try{const c=await call('clock',body); clockBusy=false; revision++; setClock(c); toast(text)}
          catch(e){clockBusy=false; setClock(clock); toast('The clock did not change. '+reason(e),true)}
          setTimeout(poll,300);
        }
        for(const b of $('speeds').children)b.onclick=()=>+b.value?changeClock({speedMultiplier:+b.value,paused:false},'The clock runs at '+b.value+'x'):changeClock({paused:true},'The clock is paused');
        for(const b of $('jumps').children)b.onclick=()=>{
          if(b.value==='sat')return changeClock({dayOfWeek:6,jumpHour:10},'The clock is at Saturday 10:00');
          // Warmup, Occupied and Setback are weekday phases, so a weekend moves to Monday.
          const day=clock.dayOfWeek%7, weekday=day===0||day===6?1:day;
          changeClock({jumpHour:+b.value,dayOfWeek:weekday},'The clock is at '+DAYS[weekday]+' '+b.firstChild.textContent);
        };
        setInterval(drawClock,250);

        // Inspector. The rows are built once for each controller, and one write bar below them serves the selected point.
        // The write bar reads the point only when it is selected, so a half-typed value survives every refresh.
        let built=null, cells=new Map(), hover=null, point=null, slot=8, watch=null, sending=false;
        const forget=()=>{trends.clear(); watch=null};
        const isOpen=()=>root.classList.contains('open'), unitOf=(c,p)=>unit(p)||c.readings.find(r=>r[1]===p.key)?.[2]||'';
        const refOf=p=>p.objectType?(SHORT[p.objectType]||p.objectType)+' '+p.instance:'';
        // The highest occupied priority wins. JavaScript lists whole-number keys in rising order.
        const activeSlot=p=>+Object.keys(p.commands||{})[0]||0;
        function buildInspector(c){
          built=c.id+c.sig; cells=new Map();
          put($('iname'),c.title); $('iname').title=c.name; put($('iid'),'#'+c.id);
          $('points').classList.toggle('plain',!c.points.some(p=>p.behaviorSummary!=null||p.outOfService!=null));
          const list=c.points.filter(p=>!isFault(p));
          $('rows').replaceChildren(...list.map(p=>{
            const value=make('b'), badge=make('small','prio'), kind=make('span','kind'), name=button('pick','',()=>{}); name.append(make('span','',p.key),make('small','',refOf(p))); name.title=p.key;
            const oos=button('switch','',e=>{e.stopPropagation(); setOut(c.id,p.key,cell)}); oos.setAttribute('role','switch'); oos.setAttribute('aria-label',p.key+' out of service');
            const row=make('tr','',make('td','',name),make('td','val',badge,value),make('td','new',kind),make('td','new',oos)), cell={value,badge,kind,name,oos,row};
            row.onclick=()=>pick(p.key); cells.set(p.key,cell); return row;
          }));
          // The same point stays selected on the next controller when it has one of that name.
          setPoint(c,cells.has(point)?point:cells.has(c.readings[0]?.[1])?c.readings[0][1]:list[0]?.key);
        }
        function setPoint(c,key){
          const p=c.values.get(key); point=key; slot=8; hover=null; watch=null; fail('');
          $('newvalue').value=$('newvalue').from=p?.value==null?'':String(+(+p.value).toFixed(2));
        }
        function pick(key){
          const c=byId.get(selected); if(!c?.values.has(key))return;
          if(key!==point)setPoint(c,key);
          showInspector(); cells.get(key)?.row.scrollIntoView({block:'nearest'});
        }
        $('rows').onkeydown=e=>{
          const by={ArrowDown:1,ArrowUp:-1}[e.key], keys=[...cells.keys()]; if(!by||!e.target.classList.contains('pick'))return;
          e.preventDefault(); const next=keys[keys.indexOf(point)+by]; if(next){pick(next); cells.get(next).name.focus({preventScroll:true})}
        };
        async function setOut(id,key,cell){
          const next=cell.oos.getAttribute('aria-checked')!=='true'; cell.oos.disabled=cell.outBusy=true; cell.oos.setAttribute('aria-checked',next);
          try{await call('out-of-service',{deviceId:id,pointName:key,outOfService:next}); toast(key+(next?' is out of service. Its value stays until you write one.':' is back in service'))}
          catch(e){cell.oos.setAttribute('aria-checked',!next); toast(key+' did not change. '+reason(e),true)}
          finally{cell.oos.disabled=cell.outBusy=false; await poll()}
        }
        function showInspector(){
          const c=byId.get(selected), open=isOpen(); $('reopen').hidden=open||!c; if(!c)return;
          put($('reopenname'),'Inspect '+c.title); $('reopen').title='Inspect '+c.title; $('reopen').setAttribute('aria-label','Inspect '+c.title); if(!open)return;
          if(built!==c.id+c.sig)buildInspector(c);
          setState($('idot'),c);
          if(put($('facts'),[c.vendor+' '+c.model,c.network==null?'On the adapter':'Net '+c.network,c.network!=null&&'MAC '+c.mac,c.location,c.activePhase,'ASHRAE vendor '+c.vendorId].filter(Boolean).join(' · ')))$('facts').title=$('facts').textContent;
          put($('istate'),c.state[0]==='ok'?'':c.state[1]); $('istate').className=c.state[0];
          for(const p of c.points){
            const cell=cells.get(p.key), at=activeSlot(p); if(!cell)continue;
            put(cell.value,shown(p,unitOf(c,p))); cell.badge.hidden=!at; put(cell.badge,'P'+at); cell.badge.title=at?'Priority '+at+': '+slotName(at):'';
            const summary=p.behaviorSummary||'Built in'; if(put(cell.kind,summary))cell.kind.title=summary;
            if(!cell.outBusy)cell.oos.setAttribute('aria-checked',!!p.outOfService);
            cell.row.classList.toggle('picked',p.key===point); cell.name.setAttribute('aria-pressed',p.key===point);
          }
          const flags=c.points.filter(isFault);
          put($('faultpoints'),flags.map(p=>p.key+': '+(p.value===1?'Fault active':'Normal')).join(', ')||'None');
          showWriteBar(c); drawTrend(c); edges($('pointscroll'));
        }

        // Write bar. Only outputs and values have a priority array. An input that is out of service takes a value directly.
        const slotName=n=>PRIORITY[n]||'Available';
        const fail=text=>{put($('writeissue'),text); $('newvalue').setAttribute('aria-invalid',!!text)};
        function showWriteBar(c){
          const p=c.values.get(point); $('writebar').hidden=!p; if(!p)return;
          const u=unitOf(c,p), at=activeSlot(p), held=p.commands, can=!legacy&&p.writable, hint=/^Binary/.test(p.objectType||'')?'0 or 1':p.numberOfStates?'1 to '+p.numberOfStates:u;
          put($('pname'),p.key); $('pname').title=p.key; put($('pref'),refOf(p)); put($('pvalue'),shown(p,u)); $('pedit').hidden=p.behaviorSummary==null;
          put($('pstatus'),[at?'Active at Priority '+at+' — '+slotName(at):p.outOfService||p.behaviorSummary==null?'':p.behaviorSummary==='Manual'?'No behavior. It keeps its value.':'Driven by '+p.behaviorSummary,p.outOfService&&'Out of service, so the simulation does not change it'].filter(Boolean).join(' · '));
          $('pstatus').classList.toggle('on',at>0||!!p.outOfService);
          $('nowrite').hidden=!legacy; $('locked').hidden=legacy||can; $('writer').hidden=!can; $('array').hidden=!held;
          put($('lockedtext'),(p.objectType||'This point').replace(/([a-z])(?=[A-Z])/g,'$1 ')+' is driven by simulation logic. Toggle Out of Service (OOS) above to inject a test value.');
          $('newvalue').setAttribute('aria-label','New value for '+p.key); put($('newunit'),hint); $('newunit').hidden=!hint;
          put($('send'),held?'Write at P'+slot+' ('+(SLOT[slot]||slotName(slot))+')':'Write value'); $('send').disabled=sending;
          const release=$('release'), stored=!!held&&slot in held; release.hidden=!held; put(release,'Release P'+slot); release.disabled=sending||!stored; release.title=stored?'Clear priority '+slot:'Priority '+slot+' holds no value';
          for(const b of [...$('quick').children,...$('slots').children])if(b.value){
            const n=+b.value, own=!!held&&n in held; b.setAttribute('aria-pressed',n===slot); b.classList.toggle('held',own); b.classList.toggle('live',own&&n===at);
            b.title='Priority '+n+': '+slotName(n)+'. '+(own?(n===at?'Active now at ':'Stored, but priority '+at+' is active. Value ')+withUnit(held[n],u):'Empty');
          }
          $('allslots').setAttribute('aria-pressed',!SLOT[slot]&&slot!==10);
        }
        for(let n=1;n<=16;n++){const b=button('','',()=>setSlot(n)); b.value=n; b.append(make('b','','P'+n),make('span','',slotName(n))); $('slots').append(b)}
        for(const b of $('quick').children)if(b.value)b.onclick=()=>setSlot(+b.value);
        function setSlot(n){slot=n; const c=byId.get(selected); if(c)showWriteBar(c)}
        $('allslots').onclick=()=>{
          const open=$('slots').hidden; $('slots').hidden=!open; $('allslots').setAttribute('aria-expanded',open);
          if(open)flash($('slots'),[{opacity:0,transform:'translateY(-4px)'},{}],{duration:150,easing:'ease-out'}); edges($('pointscroll'));
          cells.get(point)?.row.scrollIntoView({block:'nearest'});
        };
        async function command(value){
          const c=byId.get(selected), key=point, at=slot, array=!!c.values.get(key).commands;
          fail(''); sending=true; showWriteBar(c);
          try{
            const wins=(await call('write',{deviceId:c.id,pointName:key,value,...(array&&{priority:at})})).point?.priority;
            toast(key+(value===null?' is released from P'+at:!array?' is '+value:wins<at?': '+value+' is stored at P'+at+', but P'+wins+' is still active':' is '+value+' at P'+at));
          }catch(e){if(selected===c.id&&point===key)fail(reason(e)); else toast(key+' did not change. '+reason(e),true)}
          finally{sending=false; const now=byId.get(selected); if(now)showWriteBar(now); poll()}
        }
        $('send').onclick=()=>{const v=$('newvalue').value.trim().replace(',','.'); if(v===''||!Number.isFinite(+v)){fail('Enter a number.'); $('newvalue').focus(); return} command(+v)};
        $('release').onclick=()=>command(null);
        $('newvalue').oninput=()=>fail('');
        $('newvalue').onfocus=()=>$('newvalue').select();
        $('newvalue').onkeydown=e=>{
          const n=$('newvalue'); if(e.key==='Enter'&&!sending)$('send').click();
          if(e.key==='Escape'&&n.value!==n.from){e.stopPropagation(); n.value=n.from; fail('')}
        };
        $('unlock').onclick=async()=>{const cell=cells.get(point); $('unlock').disabled=true; await setOut(selected,point,cell); $('unlock').disabled=false; if(!$('writer').hidden)$('newvalue').focus()};
        $('pedit').onclick=()=>editBehavior(selected,point);

        // The main point has two minutes of history. Another point starts with the 20 seconds the host keeps.
        const seed=p=>{const h=p.history20||[]; return h.filter((v,i)=>(h.length-1-i)%2===0)};
        function trendOf(c,p){
          if(p===c.main)return trends.get(c.id)||[];
          if(watch?.id!==c.id||watch.key!==p.key)watch={id:c.id,key:p.key,list:seed(p)};
          return watch.list;
        }
        function drawTrend(c){
          const p=c.values.get(point); if(!p)return;
          const t=trendOf(c,p), u=unitOf(c,p), [lo,hi]=scale(t);
          const d=series(t,lo,hi,40,60,4), svg=$('trend'), line=svg.querySelector('line');
          svg.querySelector('.line').setAttribute('d',d);
          svg.querySelector('.area').setAttribute('d',t.length>1?d+'L100 40L'+((60-t.length)*100/59).toFixed(2)+' 40Z':'');
          const at=hover==null?t.length-1:Math.max(0,Math.min(t.length-1,hover-60+t.length));
          line.setAttribute('visibility',hover==null||!t.length?'hidden':'visible');
          const x=(60-t.length+at)*100/59; line.setAttribute('x1',x); line.setAttribute('x2',x);
          const ago=(t.length-1-at)*2, fast=clock&&!clock.paused&&clock.speedMultiplier>1?' at '+clock.speedMultiplier+'x':'';
          put($('trendname'),p.key); put($('trendvalue'),(hover!=null&&ago?ago+' s ago  ':'')+shown({...p,value:hover==null?p.value:t[at]??p.value},u));
          put($('trendrange'),'Last 2 min'+fast+(t.length?' · '+number(Math.min(...t),p.numberOfStates?0:1)+' to '+withUnit(Math.max(...t),u):''));
        }
        $('trend').onpointermove=e=>{const r=$('trend').getBoundingClientRect(); hover=Math.round((e.clientX-r.left)/r.width*59); const c=byId.get(selected); if(c)drawTrend(c)};
        $('trend').onpointerleave=()=>{hover=null; const c=byId.get(selected); if(c)drawTrend(c)};

        // Behavior editor. A dialog that reads its fields only on Apply Live.
        const kindOf=(spec,summary='')=>{
          const name=String(spec?.kind||spec?.type||summary.split(/[^A-Za-z ]/)[0]).replace(/\s/g,'').toLowerCase();
          return Object.keys(KINDS).find(k=>name===k.toLowerCase())||Object.keys(KINDS).find(k=>name.startsWith(k.toLowerCase()));
        };
        function field(label,node){const n=make('label','field',make('span','',label),node); return n}
        function control(type,value,label){
          if(type==='switch'){const b=button('switch','',()=>b.setAttribute('aria-checked',b.getAttribute('aria-checked')!=='true')); b.setAttribute('role','switch'); b.setAttribute('aria-label',label); b.setAttribute('aria-checked',!!value); b.read=()=>b.getAttribute('aria-checked')==='true'; return b}
          const n=make(type==='code'?'textarea':'input'); n.value=value??''; n.spellcheck=false; n.setAttribute('autocomplete','off');
          if(!type)n.inputMode='decimal'; else n.className='code'; if(type==='code'){n.rows=2; n.placeholder='22 + 2 * sin(t / 600)'} if(type==='ref'||type==='optional')n.placeholder='Point or Device.Point';
          n.read=()=>{
            const v=n.value.trim(), num=+v.replace(',','.'), bad=type?!v&&type!=='optional':v===''||!Number.isFinite(num); n.setAttribute('aria-invalid',bad);
            if(bad)throw Object.assign(Error((type?'Fill in ':'Enter a number for ')+label+'.'),{at:n});
            return type?v||undefined:num;
          };
          n.oninput=()=>n.removeAttribute('aria-invalid'); return n;
        }
        // One field holds the value of a time window: a number, an expression, or any behavior as JSON.
        // Templates may also call the text of an expression "formula" or "expr".
        const plain=s=>s?.kind==='expression'?{kind:s.kind,expression:s.expression??s.formula??s.expr??''}:s;
        const toText=s=>s==null?'':s.kind==='constant'?String(s.value):s.kind==='expression'?plain(s).expression:JSON.stringify(s);
        const fromText=v=>v[0]==='{'?JSON.parse(v):Number.isFinite(+v)?{kind:'constant',value:+v}:{kind:'expression',expression:v};
        const readBehavior=(n,label)=>{const v=n.read(); try{return fromText(v)}catch{n.setAttribute('aria-invalid',true); throw Object.assign(Error('The JSON of '+label+' is not valid.'),{at:n})}};
        function ruleRow(rule){
          const name=control('text',rule.name,'the window name'), from=control('text',rule.from,'the start time'), to=control('text',rule.to,'the end time'), value=control('text',toText(rule.behavior),'the window value');
          name.placeholder='Name'; from.placeholder='07:00'; to.placeholder='18:00'; value.placeholder='Value or expression'; from.className=to.className='code time';
          [[name,'Window name'],[from,'From'],[to,'To'],[value,'Value or expression']].forEach(([n,l])=>n.setAttribute('aria-label',l));
          const picked=new Set((rule.days||[]).map(d=>d%7)), days=make('div','days',...[1,2,3,4,5,6,0].map(d=>{
            const b=button('',DAYS[d].slice(0,2),()=>{picked.has(d)?picked.delete(d):picked.add(d); b.setAttribute('aria-pressed',picked.has(d))}); b.setAttribute('aria-label',DAYS[d]); b.setAttribute('aria-pressed',picked.has(d)); return b;
          }));
          const n=make('div','rule',name,from,to,button('btn tiny','Remove',()=>n.remove()),days,value);
          n.read=()=>{
            for(const t of [from,to])if(!/^([01]\d|2[0-3]):[0-5]\d$|^24:00$/.test(t.read())){t.setAttribute('aria-invalid',true); throw Object.assign(Error('Write times as HH:mm, such as 07:00.'),{at:t})}
            if(!picked.size)throw Object.assign(Error('Pick at least one day for '+name.read()+'.'),{at:days.firstChild});
            return{name:name.read(),days:[...picked].sort(),from:from.read(),to:to.read(),behavior:readBehavior(value,name.read())};
          };
          return n;
        }
        function editBehavior(id,key){
          const c=byId.get(id), p=c.values.get(key), start=plain(p.behavior), now=+number(p.value,2), box=$('behavior'), kinds=$('kinds'), form=$('bform'), issue=$('bissue'), apply=$('bapply');
          let kind=kindOf(start,p.behaviorSummary), read;
          put($('bname'),'Behavior of '+key); put($('bdevice'),c.title+' · '+refOf(p));
          kinds.replaceChildren(...Object.entries(KINDS).map(([k,[label]])=>{const b=button('',label,()=>{kind=k; draw()}); b.value=k; return b}));
          const setpoint=c.points.find(p=>/sp$|set.?p/i.test(p.key))?.key||'', starts={now,main:c.readings[0]?.[1]||'',setpoint};
          function draw(){
            for(const b of kinds.children)b.setAttribute('aria-pressed',b.value===kind);
            put(issue,''); apply.disabled=!kind; form.className='form '+(kind||'none');
            // The built-in controller program is none of these functions, so none is marked.
            if(!kind){form.replaceChildren(make('p','soft',(p.behaviorSummary||'Controller logic')+' drives this point now. Pick a function to replace it.')); edges($('bbody')); return}
            const own=kindOf(start)===kind&&start||{};
            if(kind==='schedule'){
              const rules=make('div','rules',...(own.rules||[{name:'Occupied',days:[1,2,3,4,5],from:'07:00',to:'18:00',behavior:{kind:'constant',value:now}}]).map(ruleRow));
              const fallback=control('text',toText(own.fallback??{kind:'constant',value:now}),'the value outside these times');
              form.replaceChildren(rules,button('btn tiny','Add time window',()=>rules.append(ruleRow({name:'Window '+(rules.children.length+1),days:[1,2,3,4,5],from:'18:00',to:'22:00',behavior:{kind:'constant',value:now}}))),field('Outside these times',fallback));
              read=()=>({kind,rules:[...rules.children].map(r=>r.read()),fallback:readBehavior(fallback,'the value outside these times')});
            }else{
              const inputs=KINDS[kind].slice(1).map(([k,label,first,type])=>[k,label,control(type,own[k]??starts[first]??first,label)]);
              form.replaceChildren(...inputs.map(([,label,n])=>field(label,n)));
              if(kind==='expression')form.append(make('p','soft','Use t, hour, minute, dayOfWeek, occupied, min, max, clamp, sin, if, lerp, local("Point") and ref("Device.Point").'));
              // Keep settings of this behavior that have no field here, such as a random seed.
              read=()=>({...own,kind,...Object.fromEntries(inputs.map(([k,,n])=>[k,n.read()]))});
            }
            edges($('bbody'));
          }
          apply.onclick=async()=>{
            put(issue,''); let spec; try{spec=read()}catch(e){put(issue,e.message); e.at?.focus(); return}
            delete spec.type; apply.disabled=true;
            try{const r=await call('devices/'+id+'/points/'+encodeURIComponent(key)+'/behavior',spec,'PUT'); toast(key+' now follows '+(r.behaviorSummary||KINDS[kind][0])); box.close(); poll()}
            catch(e){put(issue,reason(e))}
            finally{apply.disabled=false}
          };
          box.showModal(); draw(); $('bbody').scrollTop=0; flash(box,[{opacity:0,transform:'translateY(8px)'},{}],{duration:150,easing:'ease-out'});
        }
        $('bcancel').onclick=()=>$('behavior').close();
        // Only a press that starts on the backdrop closes the dialog, so selecting text past its edge does not.
        $('behavior').onpointerdown=e=>{if(e.target===$('behavior'))$('behavior').close()};

        // The inspector floats over the fleet, which keeps its full width. Below 900 px the page behind it is inert.
        const narrow=matchMedia('(max-width:899px)');
        function inspect(open){
          const was=isOpen(), modal=open&&narrow.matches; root.classList.toggle('open',open); keep('fieldnode.inspector.open',open);
          for(const id of ['fleet','top','drawer'])$(id).inert=modal; $('inspector').inert=!open;
          showInspector();
          if(modal)$('close').focus({preventScroll:true}); else if(was&&!open)$('reopen').focus({preventScroll:true});
        }
        narrow.onchange=()=>inspect(isOpen());
        function select(id,open){
          if(selected!==id)$('pointscroll').scrollTop=0; selected=id; keep('fieldnode.inspector.openDeviceId',id);
          for(const [key,t] of tiles)t.b.setAttribute('aria-pressed',key===id);
          if(view==='table')table.draw(); if(view==='tree')tree.draw();
          if(open)inspect(true); else showInspector();
        }
        $('reopen').onclick=()=>select(selected,true);
        $('close').onclick=$('scrim').onclick=()=>inspect(false);
        const WIDTH=[420,860,560], inspector=$('inspector');
        const setWidth=(px,save)=>{const v=Math.round(Math.max(WIDTH[0],Math.min(WIDTH[1],innerWidth,px))); root.style.setProperty('--w',v+'px'); $('edge').setAttribute('aria-valuenow',v); if(save)keep('fieldnode.inspector.width',v)};
        $('edge').onpointerdown=e=>{
          const x=e.clientX, w=inspector.offsetWidth, edge=$('edge'); let next=w; edge.setPointerCapture(e.pointerId); root.classList.add('widen');
          edge.onpointermove=m=>setWidth(next=w+x-m.clientX); edge.onpointerup=edge.onpointercancel=()=>{edge.onpointermove=edge.onpointerup=edge.onpointercancel=null; root.classList.remove('widen'); if(next!==w)setWidth(next,true)};
        };
        // It starts below the toolbar, so the search, groups and views stay in reach.
        const tools=document.querySelector('.tools'); new ResizeObserver(()=>root.style.setProperty('--tools',tools.offsetHeight+'px')).observe(tools);
        $('edge').ondblclick=()=>setWidth(WIDTH[2],true);
        $('edge').onkeydown=e=>{const by={ArrowLeft:40,ArrowRight:-40}[e.key]; if(by){e.preventDefault(); setWidth(inspector.offsetWidth+by,true)}};
        addEventListener('keydown',e=>{
          if($('behavior').open)return;
          if(e.key==='Escape'){if(!$('templates').hidden)menu(false,true); else if(isOpen()&&!e.target.closest?.('#drawer'))inspect(false)}
          if(e.key==='/'&&!/INPUT|TEXTAREA/.test(e.target.tagName)&&!(isOpen()&&narrow.matches)){e.preventDefault(); $('search').focus()}
        });

        // Fault Lab. A click breaks the picked controller, or every controller that supports the fault.
        let target=Number(keep('target'))||null, fits=new Map();
        const targets=virtual($('targetlist'),30,()=>{const n=make('div','branch',make('b'),make('span','soft'),make('span','state')); n.setAttribute('role','option'); return n},(n,r)=>{
          put(n.children[0],r.name); n.children[0].title=r.name; put(n.children[1],r.id?'#'+r.id:''); put(n.children[2],r.fault?faultName[r.fault]||r.fault:''); n.setAttribute('aria-selected',r.id===target);
        },r=>{target=r.id; keep('target',target||''); $('targets').hidePopover(); $('target').focus(); showFault()});
        function showTargets(){
          const words=$('targetfind').value.toLowerCase().split(/\s+/).filter(Boolean);
          targets.rows=[{key:'all',id:null,name:'All controllers',fault},...devices.map(c=>({key:c.id,id:c.id,name:c.title,fault:c.fault,text:c.text}))].filter(r=>words.every(w=>(r.text||'all controllers').includes(w)));
          if(!targets.rows.some(r=>r.key===targets.cursor))targets.cursor=targets.rows[0]?.key; $('targetnone').hidden=targets.rows.length>0; targets.draw();
        }
        $('targets').onbeforetoggle=e=>{
          if(e.newState!=='open')return;
          const r=$('target').getBoundingClientRect(), below=innerHeight-r.bottom, up=below<340&&r.top>below, s=$('targets').style;
          s.left=Math.max(8,Math.min(r.left,innerWidth-328))+'px'; s.top=up?'auto':r.bottom+5+'px'; s.bottom=up?innerHeight-r.top+5+'px':'auto'; s.setProperty('--room',(up?r.top:below)-60+'px');
          $('targetfind').value=''; targets.cursor=target||'all'; showTargets();
        };
        $('targets').ontoggle=e=>{if(e.newState==='open'){$('targetlist').scrollTop=targets.rows.findIndex(r=>r.key===targets.cursor)*30-135; targets.draw();$('targetfind').focus()}};
        $('targetfind').oninput=()=>{targets.cursor=null; $('targetlist').scrollTop=0; showTargets()};
        $('targetfind').onkeydown=e=>{if(/^(Arrow(Up|Down)|Page|Enter)/.test(e.key))targets.key(e)};
        function buildFaults(){
          $('faultgroups').replaceChildren(...FAULTS.map(([title,list])=>make('section','group'+(list.length>2?' two':''),make('h3','',title),make('div','',...list.map(([key,name,breaks,spot])=>{
            const b=button('fault','',()=>setFault(b.getAttribute('aria-pressed')==='true'?'none':key)); b.append(make('b','',name),make('span','',breaks),make('span','soft',spot));
            b.value=key; b.hint=spot; b.setAttribute('aria-pressed','false'); return b;
          })))));
        }
        function showFault(){
          const c=byId.get(target), hit=devices.filter(d=>d.fault), now=c?c.fault:fault, one=new Set(hit.map(d=>d.fault)).size===1, title=f=>faultName[f]||f;
          put($('targetname'),c?c.title+' #'+c.id:'All controllers'); $('target').title=$('targetname').textContent;
          for(const b of all('.fault')){const off=!!c&&fits.get(b.value)?.has(c.id)===false; b.setAttribute('aria-pressed',b.value===now); b.disabled=off||busy>0; b.classList.toggle('off',off); put(b.lastChild,off?'This controller has no equipment for this fault.':b.hint)}
          put($('active'),hit.length?(one?title(hit[0].fault)+' is active on '+(hit.length>1?plural(hit.length,'controller'):hit[0].title):hit.length<4?hit.map(d=>d.title+': '+title(d.fault)).join(', '):hit.length+' controllers have different faults')+'.'+(now?' Click '+title(now)+' again to clear it.':'')
            :fault?title(fault)+' is on, but no controller in this template supports it.':'No fault is active. Click one to apply it to '+(c?c.title:'every controller that supports it')+'.');
          $('active').title=$('active').textContent; $('clear').disabled=!(fault||hit.length)||busy>0;
          if($('targets').matches(':popover-open'))showTargets();
        }
        async function setFault(name,id=target){
          busy++; revision++; showFault();
          try{const r=await call('fault',{fault:name,deviceId:id}); if(id==null)fault=on(name); for(const c of devices)c.fault=on(r.deviceFaults[c.id]); toast(on(name)?faultName[name]+' is active':id==null?'All faults are cleared':'The fault is cleared')}
          catch(e){toast('The fault did not change. '+reason(e),true)}
          finally{busy--; revision++; showFault(); setTimeout(poll,1100)}
        }
        $('clear').onclick=()=>setFault('none',null);

        const time=new Intl.DateTimeFormat('en-GB',{hour:'2-digit',minute:'2-digit',second:'2-digit',fractionalSecondDigits:1});
        const waitingForWire=$('wireempty').textContent;
        function showWire(packets){
          if(!packets?.length){
            $('packets').replaceChildren(); $('wire').hidden=true; $('wireempty').hidden=false;
            if(oversized)put($('wireempty'),'The snapshot is too large to list packets.');
            else if(!packets)put($('wireempty'),'This simulator version counts packets but does not list them. The RX and TX totals are in the top bar.');
            else put($('wireempty'),lastSeq==null?waitingForWire:'No packets in the last minute.');
            return;
          }
          // The server expires rows even when no new packet arrives. A restart can reuse a sequence number.
          const body=$('packets'), fresh=new Map(packets.slice(0,200).map(p=>[p.seq,p]));
          for(const row of [...body.rows]){
            if(fresh.has(row.seq)&&fresh.get(row.seq).utc===row.utc)fresh.delete(row.seq); else row.remove();
          }
          const box=$('wire'), before=box.scrollHeight, reading=box.scrollTop>4;
          const live=lastSeq!=null&&packets[0].seq>lastSeq; lastSeq=packets[0].seq; box.hidden=false; $('wireempty').hidden=true;
          const rows=[...fresh.values()].sort((a,b)=>b.seq-a.seq).map(p=>{
            const dir=String(p.dir).toUpperCase(), when=new Date(p.utc), sum=make('td','sum',p.summary||''); sum.title=p.summary||'';
            const row=make('tr','',make('td','',isNaN(when)?'--':time.format(when)),make('td',dir==='TX'?'tx':'rx',dir),make('td','',p.remoteIp+':'+p.remotePort),
              make('td','',p.deviceId?'#'+p.deviceId:'all'),make('td','',p.service||'--'),sum,make('td','',String(p.bytes)));
            row.seq=p.seq; row.utc=p.utc;
            if(live)flash(row,[{background:'#DFE9F9'},{}],{duration:900}); return row;
          });
          body.prepend(...rows);
          if(reading)box.scrollTop+=Math.max(0,box.scrollHeight-before);
          edges(box);
        }

        // Templates. The menu in the top bar and the cards in the studio load the same presets.
        const NEEDS_TEMPLATES='This simulator version has no templates. It always runs the built-in lab.';
        const json=$('json'), labelOf=p=>p.name.includes(p.deviceCount)?p.name:p.name+' ('+p.deviceCount+')';
        let source='', loadedId=null, armed=null, listed=false, templateBusy=false, pendingLoad=null, oversized=false, readRun=0;
        const dirty=()=>json.value!==source;
        const templateOf=()=>template||{id:'built-in',name:'Built-in lab',deviceCount:devices.length};
        function buildTemplates(){
          const now=templateOf(), off=!template||templateBusy, presetsOff=templateBusy||!template&&!oversized;
          put($('templatename'),oversized&&!template?'Choose a preset':(template?.custom?template.name:now.id==='built-in'?now.name:now.id)+' ('+now.deviceCount+')'); $('template').title=template?template.name+(template.description?'. '+template.description:''):oversized?'Choose a smaller preset':NEEDS_TEMPLATES;
          const item=(text,checked,click,disabled)=>{const b=button('',text,()=>{menu(false,true); click()}); b.setAttribute('role','menuitemradio'); b.setAttribute('aria-checked',checked); b.disabled=disabled; b.title=disabled?NEEDS_TEMPLATES:''; return b};
          const own=!!template?.custom, sig=JSON.stringify([presets,now.id,own,off,presetsOff]); if(sig===buildTemplates.sig)return; buildTemplates.sig=sig;
          $('templates').replaceChildren(...presets.map(p=>item(p.id+' ('+p.deviceCount+')',!own&&p.id===now.id,()=>loadPreset(p),presetsOff)),item('Custom JSON...',own,()=>{show('studio'); json.focus()},false));
          $('presets').replaceChildren(...presets.map(p=>{
            const active=!own&&p.id===now.id, b=button('btn small',active?'Load again':'Load Preset',()=>loadPreset(p)); b.disabled=presetsOff; b.title=template||oversized?'':NEEDS_TEMPLATES; b.setAttribute('aria-label',(active?'Load again: ':'Load Preset: ')+p.name);
            const n=make('article','preset',make('h3','',labelOf(p)),make('p','soft',p.description||''),make('div','bar',make('span','soft',p.pointCount?plural(p.pointCount,'point'):plural(p.deviceCount,'controller')),b)); if(active)n.setAttribute('aria-current','true'); return n;
          }));
          for(const id of ['reload','upload','validate','apply']){$(id).disabled=off; $(id).title=template?'':NEEDS_TEMPLATES}
          json.readOnly=!template; json.placeholder=template?'':NEEDS_TEMPLATES;
          $('download').disabled=!template;
        }
        function result(text,kind='',list=[]){
          const box=$('jsonresult'); box.className=kind;
          box.replaceChildren(...text?[make('b','',text)]:[],...list.slice(0,50).map(e=>{
            const line=/line (\d+)/i.exec(e); return line?button('',e,()=>goTo(+line[1])):make('span','',e);
          }),...list.length>50?[make('span','',list.length-50+' more errors')]:[]);
        }
        function goTo(line){
          const lines=json.value.split('\n'), at=lines.slice(0,line-1).join('\n').length+(line>1?1:0);
          json.focus(); json.setSelectionRange(at,at+(lines[line-1]||'').length); json.scrollTop=Math.max(0,(line-4)*18);
        }
        function syntax(text){
          try{const v=JSON.parse(text); return v&&typeof v==='object'&&!Array.isArray(v)?null:'The template must be one JSON object.'}
          catch(e){
            let m=/line (\d+) column (\d+)/.exec(e.message), at=/position (\d+)/.exec(e.message);
            if(!m&&at){const head=text.slice(0,+at[1]).split('\n'); m=[0,head.length,head.at(-1).length+1]}
            if(!m&&/end of/i.test(e.message)){const l=text.split('\n'); m=[0,l.length,l.at(-1).length+1]}
            return(m?'Line '+m[1]+', column '+m[2]+': ':'')+e.message.replace(/ in JSON.*| at line.*|JSON\.parse: /g,'');
          }
        }
        function jsonState(){put($('jsonstate'),pendingLoad?'Checking load':!template?'':dirty()?'Changed, not applied':!loadedId?'Current JSON not loaded':'Matches the simulator')}
        async function readCurrent(){
          const run=++readRun, prior=json.value;
          loadedId=template.id+template.deviceCount;
          try{
            const text=await(await request('templates/current',undefined,'GET',20000)).text();
            if(run!==readRun||json.value!==prior)return;
            json.value=source=text; armed=null; result(''); edges(json)
          }catch(e){if(run!==readRun)return; loadedId=null; result('The current template did not load. '+reason(e),'bad')}
          jsonState();
        }
        async function validate(){
          const wrong=syntax(json.value); if(wrong){result('1 error','bad',[wrong]); return false}
          setBusy(true);
          try{
            const r=await call('templates/validate',json.value,'POST',20000);
            if(r.valid)result('Valid. '+plural(r.deviceCount,'controller')+' and '+plural(r.pointCount,'point')+'.','ok'); else result(plural(r.errors.length,'error'),'bad',r.errors);
            return r.valid;
          }catch(e){result('The template was not checked.','bad',e.list||[reason(e)]); return false}
          finally{setBusy(false)}
        }
        const setBusy=v=>{templateBusy=v; root.classList.toggle('loading',v); buildTemplates()};
        function loaded(t,{body,prior}){
          template=t; forget(); facts.clear(); built=armed=null; signature=null;
          toast(t.name+' runs now with '+plural(t.deviceCount,'controller'));
          if(body.templateJson!=null){
            source=body.templateJson; loadedId=t.id+t.deviceCount;
            result(dirty()?'Applied. New edits are still local.':'Applied to the simulator.','ok');
          }else{if(json.value===prior)source=prior; loadedId=null; result('')}
        }
        function observeSite(t,id){
          if(pendingLoad&&t){
            const attempt=pendingLoad; pendingLoad=null;
            if(id===attempt.id)loaded(t,attempt);
            else{
              const message='Could not confirm the load. Active template: '+t.name;
              result(message,'warn'); toast(message,true);
            }
          }
          showTemplate(t);
        }
        async function loadSite(body,name){
          const id=Array.from(crypto.getRandomValues(new Uint8Array(16)),n=>n.toString(16).padStart(2,'0')).join('');
          const attempt={id,body,prior:json.value};
          setBusy(true); revision++; readRun++; pendingLoad=null;
          try{
            const r=await call('templates/load',body,'POST',60000,{'X-Load-Id':id});
            if(!r.template?.id)throw Error();
            oversized=false;
            loaded({...r.template,custom:body.templateJson!=null},attempt);
          }catch(e){
            if(e.status>=400&&e.status<500||e.status===503&&(e.retryAfter||e.code==='templateResponseTooLarge')){
              result(name+' was not loaded.','bad',e.list||[reason(e)]); toast(name+' was not loaded. '+reason(e),true)
            }else{
              pendingLoad=attempt; loadedId=armed=null; oversized=false;
              const message='Load unconfirmed. Checking the active template.';
              result(message,'warn'); toast(message,true);
            }
          }finally{revision++; setBusy(false); jsonState(); poll()}
        }
        function loadPreset(p){
          if(dirty()&&armed!==p.id){armed=p.id; show('studio'); result('Your JSON changes are not applied. Load '+p.name+' again to discard them, or download them first.','warn'); return}
          loadSite({presetId:p.id},p.name);
        }
        json.oninput=()=>{armed=null; jsonState(); if($('jsonresult').className)result('')};
        $('validate').onclick=validate;
        $('apply').onclick=async()=>{if(await validate())loadSite({templateJson:json.value},'The template')};
        $('reload').onclick=()=>{if(dirty()&&armed!=='reload'){armed='reload'; result('Your JSON changes are not applied. Click Reload current again to discard them.','warn'); return} readCurrent()};
        $('download').onclick=()=>{
          const a=make('a'), url=URL.createObjectURL(new Blob([json.value],{type:'application/json'})); a.href=url;
          a.download=(template?.id||'template').replace(/[^\w.-]+/g,'-')+'.json'; a.click(); setTimeout(()=>URL.revokeObjectURL(url),1e4);
        };
        $('upload').onclick=()=>$('file').click();
        $('file').onchange=async()=>{
          const f=$('file').files[0]; $('file').value=''; if(!f)return;
          if(f.size>8e6)return result(f.name+' is larger than 8 MB.','bad');
          json.value=await f.text(); armed=null; jsonState(); edges(json); await validate();
        };
        function menu(open,focus){
          $('templates').hidden=!open; $('template').setAttribute('aria-expanded',open);
          if(open){flash($('templates'),[{opacity:0,transform:'translateY(-4px)'},{}],{duration:150,easing:'ease-out'}); ($('templates').querySelector('[aria-checked=true]:enabled')||$('templates').querySelector(':enabled')).focus()} else if(focus)$('template').focus();
        }
        $('template').onclick=()=>menu($('templates').hidden);
        $('templates').onkeydown=e=>{
          const items=all('button:enabled',$('templates')), by={ArrowDown:1,ArrowUp:-1}[e.key]; if(e.key==='Tab')menu(false);
          if(by){e.preventDefault(); items.at((items.indexOf(document.activeElement)+by)%items.length).focus()}
        };
        addEventListener('pointerdown',e=>{
          const site=!$('templates').hidden&&!e.target.closest('.picker'); if(site)menu(false);
          // The click that closes a menu does nothing else.
          if(site&&!e.target.closest('header')||$('targets').matches(':popover-open')&&!e.target.closest('#targets,#target'))addEventListener('click',c=>{c.stopPropagation(); c.preventDefault()},{capture:true,once:true});
        },true);
        function showTemplate(t){
          template=t?.id?t:null; buildTemplates(); jsonState();
          if(template&&!listed){listed=true; call('templates').then(r=>{if(r.presets?.length){presets=r.presets; buildTemplates()}}).catch(()=>listed=false)}
          if(template&&tab==='studio'&&!templateBusy&&!pendingLoad&&!oversized&&loadedId!==template.id+template.deviceCount&&!dirty())readCurrent();
        }

        // Drawer. The tabs stay visible, so every tool is one click away while the fleet has the space.
        const drawer=$('drawer'), tabs=all('[role=tab]'); let tab=null, last=keep('tab')||'studio';
        const setHeight=(px,save)=>{const v=Math.round(Math.max(200,Math.min(innerHeight*.7,px))); drawer.style.setProperty('--h',v+'px'); $('grip').setAttribute('aria-valuenow',v); if(save)keep('drawer',v)};
        function show(name){
          tab=name; if(name)last=name; keep('tab',last); keep('drawer.open',!!name); drawer.classList.toggle('shut',!name);
          for(const t of tabs){const own=t.id==='tab-'+name, near=t.id==='tab-'+last; t.setAttribute('aria-selected',own); t.tabIndex=near?0:-1; const panel=$(t.getAttribute('aria-controls')); panel.hidden=!near; panel.inert=!name}
          put($('fold'),name?'Close':'Open'); $('fold').setAttribute('aria-expanded',!!name); $('guide').setAttribute('aria-pressed',name==='connect'); $('grip').hidden=!name;
          if(name)flash($(name),[{opacity:.2},{}],{duration:150}); if(name==='studio'&&template)showTemplate(template); refresh();
          all('.scroll',drawer).forEach(edges);
        }
        for(const t of tabs){
          t.onclick=()=>show(tab===t.id.slice(4)?null:t.id.slice(4));
          t.onkeydown=e=>{const by={ArrowRight:1,ArrowLeft:-1}[e.key]; if(by){const n=tabs.at((tabs.indexOf(t)+by)%tabs.length); show(n.id.slice(4)); n.focus()}};
        }
        $('fold').onclick=()=>show(tab?null:last);
        $('guide').onclick=()=>show(tab==='connect'?null:'connect');
        $('grip').onpointerdown=e=>{const y=e.clientY, h=drawer.offsetHeight; $('grip').setPointerCapture(e.pointerId); drawer.classList.add('drag');
          $('grip').onpointermove=m=>setHeight(h+y-m.clientY); $('grip').onpointerup=$('grip').onpointercancel=()=>{$('grip').onpointermove=null; drawer.classList.remove('drag'); setHeight(drawer.offsetHeight,true)}};
        $('grip').onkeydown=e=>{const by={ArrowUp:40,ArrowDown:-40}[e.key]; if(by){e.preventDefault(); setHeight(drawer.offsetHeight+by,true)}};
        for(const n of all('.scroll:not(.list)')){n.addEventListener('scroll',()=>edges(n),{passive:true}); n.addEventListener('toggle',()=>edges(n),true); new ResizeObserver(()=>edges(n)).observe(n)}

        // System monitor. One sample a second. Each chart keeps 60 numbers, and only text and pixels change.
        const pct=v=>v==null?'N/A':Math.round(v)+'%', degrees=v=>v==null?'N/A':Math.round(v)+' °C';
        function amount(v,step,units){
          if(v==null)return'N/A'; let i=0; while(v>=step&&i<units.length-1){v/=step; i++}
          return(v<10?+v.toFixed(1):Math.round(v).toLocaleString('en'))+' '+units[i];
        }
        const rate=v=>amount(v==null?v:v/1e3,1e3,['KB/s','MB/s','GB/s']), stored=v=>amount(v==null?v:v/1e6,1e3,['MB','GB','TB']), ram=v=>amount(v==null?v:v/1048576,1024,['MiB','GiB','TiB']);
        const pair=(a,b,f)=>a==null&&b==null?'N/A':f(a)+' / '+f(b), part=(a,b,f)=>b?f(a)+' of '+f(b):'';
        const charts=new Set(), sizes=new ResizeObserver(list=>{for(const e of list)Object.assign(e.target.chart,{w:e.contentRect.width,h:e.contentRect.height}); refresh()});
        // A card: title, chart colors, top of the chart (none fits the peak), bar or not, rows as key, label and color.
        function meter(box,title,dyes,top,bar,rows){
          const canvas=make('canvas'), dl=make('dl'), m={box,top,dyes,w:0,h:0,pen:canvas.getContext('2d'),data:dyes.map(()=>new Float32Array(60).fill(NaN)),sub:make('span','soft'),big:make('b','','--'),fill:make('div','fill'),dl};
          for(const [key,label,dye] of rows)dl.append(make('div','',make('dt',dye&&'dye-'+dye,label),m[key]=make('dd','','--')));
          canvas.setAttribute('role','img'); canvas.setAttribute('aria-label',title+', last 60 seconds'); canvas.chart=m;
          box.append(make('header','',make('h3','',title),m.sub,m.big),...bar?[m.fill]:[],dl,canvas); charts.add(m); sizes.observe(canvas); return m;
        }
        const cpu=meter($('cpucard'),'CPU',['blue'],100,false,[['temp','Temperature'],['load','Load 1m / 5m'],['own','Simulator process']]), cores=make('div','cores');
        const memory=meter($('memorycard'),'Memory',['blue'],100,true,[['own','Simulator RSS','blue'],['other','Other programs','mid'],['free','Available','rest'],['swap','Swap'],['heap','Managed heap']]);
        const net=meter($('networkcard'),'Network',['teal','amber'],0,false,[['in','RX','teal'],['out','TX','amber'],['total','Total RX / TX'],['bacnet','BACnet RX / TX'],['peak','Peak in 60 s']]);
        const disk=meter($('diskcard'),'Disk',['teal','amber'],0,true,[['in','Read','teal'],['out','Write','amber'],['used','Used'],['free','Free'],['peak','Peak in 60 s']]);
        cpu.dl.after(cores); cores.setAttribute('role','img'); cores.setAttribute('aria-label','Use of each core');
        let gpus=[], gpuKey='', sample=null, sampleAt=0, frame=0, mode='', feed=null, feedRun=0, feedTimer, streamAfter=0, basic=false, paused=false;
        const push=(m,...values)=>values.forEach((v,i)=>{m.data[i].copyWithin(0,1); m.data[i][59]=v??NaN});
        const past=(m,i,list,factor=1)=>{list=(list||[]).slice(-60); m.data[i].fill(NaN); list.forEach((v,k)=>m.data[i][60-list.length+k]=v==null?NaN:v*factor)};
        function keepGpus(list){
          const key=list.map(g=>g.index+g.name).join(); if(key===gpuKey)return; gpuKey=key;
          for(const g of gpus){sizes.unobserve(g.pen.canvas); charts.delete(g); g.box.remove()}
          gpus=list.map(g=>{const box=make('article','meter gpu'); $('meters').append(box); return meter(box,list.length>1?'GPU '+g.index:'GPU',['blue'],100,true,[['vram','VRAM','blue'],['temp','Temperature'],['power','Power'],['vendor','Vendor']])});
        }
        function take(s,steps=1){
          keepGpus(s.gpus||[]);
          if(s.utc!==sample?.utc)for(;steps>0;steps--){
            push(cpu,s.cpu?.totalPct); push(memory,s.memory?.usedPct); push(net,s.network?.rxBytesPerSec,s.network?.txBytesPerSec); push(disk,s.disk?.readBytesPerSec,s.disk?.writeBytesPerSec);
            gpus.forEach((g,i)=>push(g,s.gpus[i].utilPct));
          }
          sample=s; showStrip();
        }
        const traffic=n=>n?.rxBytesPerSec==null?null:n.rxBytesPerSec+n.txBytesPerSec;
        function showStrip(){
          const s=sample, busiest=s.gpus?.length?Math.max(...s.gpus.map(g=>g.utilPct??-1)):-1;
          put($('stripcpu'),pct(s.cpu?.totalPct)); put($('stripram'),pct(s.memory?.usedPct)); put($('stripnet'),rate(traffic(s.network))); put($('stripdisk'),pct(s.disk?.usedPct));
          $('stripgpu').hidden=!s.gpus?.length; put($('stripgpuuse'),pct(busiest<0?null:busiest));
          $('nogpu').hidden=!s.gpus||s.gpus.length>0; refresh();
        }
        // Nothing is drawn while the tab is closed or the page is in the background.
        const refresh=()=>{if(!frame&&sample&&tab==='monitor'&&!document.hidden)frame=requestAnimationFrame(drawMonitor)};
        const setFill=(m,a,b=a)=>{m.fill.style.setProperty('--a',(a||0)+'%'); m.fill.style.setProperty('--b',(b||0)+'%')};
        function drawMonitor(){
          frame=0; const {cpu:c={},memory:r={},network:n={},disk:d={}}=sample, each=c.perCorePct||[];
          for(const m of [net,disk]){m.max=0; for(const line of m.data)for(const v of line)if(v>m.max)m.max=v}
          put(cpu.big,pct(c.totalPct)); put(cpu.sub,c.coreCount?plural(c.coreCount,'core'):''); put(cpu.temp,degrees(c.tempC)); put(cpu.load,c.load1m==null?'N/A':number(c.load1m,2)+' / '+number(c.load5m,2)); put(cpu.own,c.processCpuPct==null?'N/A':number(c.processCpuPct,1)+'%');
          if(cores.count!==each.length){
            cores.count=each.length; cores.hidden=!each.length; cores.style.setProperty('--n',Math.min(each.length,32)); cores.bars=each.map(()=>make('i'));
            cores.replaceChildren(...cores.bars,...each.length>16?[]:each.map((_,i)=>make('span','','C'+i)));
          }
          each.forEach((v,i)=>cores.bars[i].style.setProperty('--v',v/100));
          const own=r.processRssBytes, share=v=>v/r.totalBytes*100;
          put(memory.big,pct(r.usedPct)); put(memory.sub,part(r.usedBytes,r.totalBytes,ram)); put(memory.own,ram(own)); put(memory.other,ram(r.usedBytes==null?null:Math.max(0,r.usedBytes-own))); put(memory.free,ram(r.availableBytes));
          put(memory.swap,r.swapTotalBytes===0?'None':part(r.swapUsedBytes,r.swapTotalBytes,ram)||'N/A'); put(memory.heap,ram(r.managedHeapBytes)); setFill(memory,share(own),share(r.usedBytes));
          put(net.big,rate(traffic(n))); if(put(net.sub,n.adapter||''))net.sub.title=n.adapter||''; put(net.in,rate(n.rxBytesPerSec)); put(net.out,rate(n.txBytesPerSec)); put(net.total,pair(n.totalRxBytes,n.totalTxBytes,stored));
          put(net.bacnet,n.bacnetRxPerSec==null?'N/A':number(n.bacnetRxPerSec)+' / '+number(n.bacnetTxPerSec)+' pkt/s'); put(net.peak,n.rxBytesPerSec==null?'N/A':rate(net.max));
          put(disk.big,pct(d.usedPct)); if(put(disk.sub,d.mount||''))disk.sub.title=d.mount||''; put(disk.in,rate(d.readBytesPerSec)); put(disk.out,rate(d.writeBytesPerSec)); put(disk.used,part(d.usedBytes,d.totalBytes,stored)||'N/A'); put(disk.free,stored(d.freeBytes)); put(disk.peak,d.readBytesPerSec==null?'N/A':rate(disk.max)); setFill(disk,d.usedPct);
          gpus.forEach((m,i)=>{
            const g=sample.gpus[i]; put(m.big,pct(g.utilPct)); if(put(m.sub,g.name))m.sub.title=g.name; put(m.vendor,g.vendor||'N/A'); put(m.temp,degrees(g.tempC)); put(m.power,g.powerW==null?'N/A':number(g.powerW,0)+' W');
            put(m.vram,part(g.vramUsedBytes,g.vramTotalBytes,ram)||'N/A'); setFill(m,g.vramTotalBytes?g.vramUsedBytes/g.vramTotalBytes*100:0);
          });
          charts.forEach(drawChart);
        }
        const dyes=getComputedStyle(document.documentElement);
        function drawChart(m){
          const {pen:g,data}=m, ratio=devicePixelRatio||1, w=Math.round(m.w*ratio), h=Math.round(m.h*ratio); if(!w||!h)return;
          if(g.canvas.width!==w||g.canvas.height!==h){g.canvas.width=w; g.canvas.height=h} else g.clearRect(0,0,w,h);
          // A quiet line stays low: the scale of a rate never ends below 4 KB/s.
          const top=m.top||Math.max(4e3,m.max), x=k=>k*w/59, y=v=>h-ratio-Math.min(1,v/top)*(h-5*ratio);
          g.lineWidth=1.5*ratio; g.lineJoin='round';
          data.forEach((line,i)=>{
            g.strokeStyle=g.fillStyle=dyes.getPropertyValue('--'+m.dyes[i]);
            // A missing sample leaves a gap.
            for(let k=0,from=-1;k<=60;k++){
              if(line[k]>=0){if(from<0){from=k; g.beginPath(); g.moveTo(x(k),y(line[k]))} else g.lineTo(x(k),y(line[k])); continue}
              if(from<0)continue;
              g.stroke();
              if(!i){g.lineTo(x(k-1),h); g.lineTo(x(from),h); g.globalAlpha=.1; g.globalCompositeOperation='destination-over'; g.fill(); g.globalAlpha=1; g.globalCompositeOperation='source-over'}
              from=-1;
            }
          });
        }
        const MODES={live:['LIVE','Streaming 1 Hz via SSE'],poll:['POLLING','The stream is not available. Reading every 2 seconds.'],basic:['POLLING','This simulator version sends only temperature and memory, every 2 seconds.'],wait:['WAITING','Reconnecting'],paused:['PAUSED','Paused']};
        function setMode(next){
          if(next===mode)return; mode=next; const off=next==='wait'||next==='paused';
          put($('stripmode'),MODES[next][0]); put($('feedmode'),MODES[next][1]); $('strip').classList.toggle('off',off); $('feeddot').classList.toggle('off',off);
        }
        // The dot dims on every second sample, in the same frame as the numbers. An animation here costs more than all the charts.
        const pulse=()=>{if(!calm.matches)for(const id of ['stripdot','feeddot'])$(id).classList.toggle('beat')};
        // Reads the history, then opens the stream. A host that refuses the stream is read every two seconds and asked again after 30.
        async function connect(){
          clearTimeout(feedTimer); feed?.close(); feed=null; const run=++feedRun; if(paused||document.hidden)return; let wait=2000;
          try{
            const {current,history}=await call('telemetry'), h=history||{}, bytes=125; if(run!==feedRun)return; basic=false;
            if(current){
              // The history has kilobits a second. The charts use bytes.
              keepGpus(current.gpus||[]); past(cpu,0,h.cpuPct); past(memory,0,h.memPct); past(net,0,h.netRxKbps,bytes); past(net,1,h.netTxKbps,bytes); past(disk,0,h.diskReadKbps,bytes); past(disk,1,h.diskWriteKbps,bytes); if(gpus[0])past(gpus[0],0,h.gpuPct);
              sample=current; showStrip();
            }
            if(performance.now()>=streamAfter)return listen(); setMode('poll'); pulse();
          }catch(e){if(run!==feedRun)return; basic=e.status===404; if(basic)wait=30000; setMode(basic?'basic':'wait')}
          feedTimer=setTimeout(connect,wait);
        }
        function listen(){
          const s=feed=new EventSource('/api/telemetry/stream'); let fresh=false;
          const lost=()=>{if(s!==feed)return; s.close(); feed=null; clearTimeout(feedTimer); if(!fresh)streamAfter=performance.now()+30000; setMode(fresh?'wait':'poll'); feedTimer=setTimeout(connect,1000)};
          const watch=()=>{clearTimeout(feedTimer); feedTimer=setTimeout(lost,6000)};
          s.addEventListener('telemetry',e=>{if(s!==feed)return; const next=JSON.parse(e.data); fresh=true; watch(); setMode('live'); take(next); pulse()});
          s.onerror=lost; watch();
        }
        // An older host still sends its temperature and memory with the health facts.
        function takeBasic(h){
          if(!basic||paused)return; const now=performance.now(), total=h.totalRamBytes, used=total&&h.availRamBytes!=null?total-h.availRamBytes:null, steps=sampleAt?Math.max(1,Math.min(60,Math.round((now-sampleAt)/1000))):1; sampleAt=now;
          take({utc:now,cpu:{tempC:h.cpuTempC},memory:{totalBytes:total,usedBytes:used,availableBytes:h.availRamBytes,usedPct:used==null?null:used/total*100,processRssBytes:h.rssBytes,managedHeapBytes:h.managedBytes},network:{adapter:h.adapter}},steps); pulse();
        }
        $('pause').onclick=()=>{paused=!paused; put($('pause'),paused?'Resume stream':'Pause stream'); setMode(paused?'paused':'wait'); connect()};
        $('strip').onclick=()=>{show('monitor'); $('monitor').scrollTo({top:0,behavior:calm.matches?'auto':'smooth'}); $('tab-monitor').scrollIntoView({block:'nearest',inline:'center'}); $('tab-monitor').focus({preventScroll:true})};
        document.addEventListener('visibilitychange',connect);

        $('iam').onclick=async()=>{
          const b=$('iam'); b.disabled=true;
          try{const r=await call('broadcast-iam',{}); toast(plural(r.sent??devices.length,'controller')+' announced with I-Am'); poll()}
          catch(e){toast(e.status===404?'This version cannot send I-Am from here. Search from YABE instead.':'I-Am was not sent. Check the connection and try again.',true)}
          finally{b.disabled=false}
        };
        // A plain HTTP page on a LAN has no clipboard API, so a hidden field does the copy.
        async function copy(text){
          if(navigator.clipboard)try{await navigator.clipboard.writeText(text); return true}catch{}
          const field=make('textarea'); field.value=text; field.style.cssText='position:fixed;opacity:0'; root.append(field); field.select();
          try{return document.execCommand('copy')}finally{field.remove()}
        }
        for(const b of all('[data-copy]'))b.onclick=async()=>{
          const list=$(b.dataset.copy), codes=all('code',list), label=b.dataset.label??=b.textContent;
          const done=await copy(codes.length?codes.map(c=>c.textContent).join('\n'):[...list.children].map((li,i)=>(i+1)+'. '+li.textContent.replace(/\s+/g,' ')).join('\n'));
          b.style.minWidth=b.offsetWidth+'px'; put(b,done?'Copied':'Not copied'); setTimeout(()=>put(b,label),1400);
        };

        function showDevices(list){
          devices=list.map(tidy); byId=new Map(devices.map(c=>[c.id,c])); routers=new Set(devices.map(c=>c.parentRouterId).filter(id=>id!=null));
          const next=devices.map(c=>c.id+c.sig).join();
          if(next!==signature){
            signature=next; for(const id of facts.keys())if(!byId.has(id)){facts.delete(id); trends.delete(id)}
            pickView(); buildGrid(); lastSample=-1e4; if(!byId.has(selected))selected=devices[0]?.id??null; if(!byId.has(target))target=null;
          }
          // A refresh after a click must not add an extra sample to a two-second trend.
          if(performance.now()-lastSample<1500)return; lastSample=performance.now();
          for(const c of devices)if(c.main?.value!=null){
            const t=trends.get(c.id)||seed(c.main).slice(0,-1);
            t.push(+c.main.value); if(t.length>60)t.shift(); trends.set(c.id,t);
          }
          const seen=watch&&byId.get(watch.id)?.values.get(watch.key); if(seen?.value!=null){watch.list.push(+seen.value); if(watch.list.length>60)watch.list.shift()}
        }
        async function poll(){
          clearTimeout(timer);
          if(document.hidden)return;
          const before=revision, run=++lastPoll, start=performance.now();
          try{
            const s=await load(); if(run!==lastPoll)return;
            if(!online){forget(); lastSample=-1e4} online=true; health=s.health;
            const current=before===revision;
            if(current&&!busy)fault=on(s.health.activeFault??s.health.fault);
            if(current&&!clockBusy)setClock(s.clock);
            oversized=false;
            if(current&&!templateBusy)observeSite(s.template,s.loadId);
            fits=new Map(s.faults?.map(f=>[f.id,new Set(f.compatibleDevices)]));
            showDevices(s.controllers); showHealth(s.health,s.metrics); showFleet(); showInspector(); showFault(); showWire(s.packets);
          }catch(e){
            if(run!==lastPoll)return;
            if(e.status===503&&!e.retryAfter&&e.message.includes('response size limit')){
              if(before===revision&&!templateBusy){
                oversized=true; online=true; showDevices([]); if(isOpen())inspect(false);
                showFleet(); showWire([]); buildTemplates();
                const r=await call('templates').catch(()=>null);
                if(run!==lastPoll)return;
                if(r?.presets?.length&&before===revision&&!templateBusy){
                  listed=true; presets=r.presets;
                  observeSite(r.active||presets.find(p=>p.id===r.activeId)||{id:r.activeId,name:r.activeId,custom:true},r.loadId);
                }
              }
            }else if(!(e.status===503&&e.retryAfter)){
              // Ask for the snapshot again after a restart, because the new host may have it.
              online=legacy=listed=false; lastTraffic=null; root.classList.add('down'); put($('ip'),'Reconnecting'); if(!devices.length)showFleet(); console.warn(e);
            }
          }
          // A large site on a slow link gets a longer pause, so the page never asks faster than it can read.
          clearTimeout(timer); timer=setTimeout(poll,Math.max(oversized?30000:2000,3*(performance.now()-start)));
        }
        document.addEventListener('visibilitychange',()=>{if(!document.hidden){lastTraffic=null; forget(); lastSample=-1e4; rates.length=0; poll()}});
        buildFaults(); buildTemplates(); setWidth(Number(keep('fieldnode.inspector.width'))||WIDTH[2]); inspect(isOpen()); setHeight(Number(keep('drawer'))||340); show(keep('drawer.open')==='true'&&tabs.some(t=>t.id==='tab-'+last)?last:null); poll(); connect();
        """;
}
