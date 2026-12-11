(() => {
  'use strict';
  let periods=[], catalog=[], symbols=[], pro=null, packet=null, prepared=null;
  let epoch=0, revision=-1, nextId=0, pageBusy=false, subscriber=null, pages=0, liveUpdates=0, displayThrough=0;
  let createdSignalOverlayInstances=0;
  let lastFitRevision=0;
  let scope='', restoring=false, active=true, saveTimer=null, lastSaved='', appearance={}, templates=Object.create(null), templatesWritable=true;
  let currentProfile='Пользовательский', hoveredBar=null, signalOverlayEnabled=true, lastFocusedSignalId=null;
  const pending=new Map(), gaps=new Map(), overlays=new Map(), drawingIds=new Set(), savedDrawings=new Map();
  const renderFigures=new Map(), blockedIndicators=new Map();
  const failedScopes=new Set();
  const layerControls=['structure','htf','swings','structureEvents','levels','events','context','donchian','kemad','pivot'];
  const diagnostics=document.getElementById('diagnostics'), status=document.getElementById('state-status');
  const legend=document.getElementById('compact-legend'), profilePicker=document.getElementById('profile-picker');
  const numberFormats=new Map();
  const profileDefinitions={
    'Пользовательский':{indicators:[],layers:[]},
    'Market Structure':{indicators:['CORE_PRICE_CHANNEL','CORE_DONCHIAN_55','CORE_PIVOT'],layers:['structure','htf','donchian','pivot','priceContext']},
    'Donchian':{indicators:['CORE_DONCHIAN_21','CORE_DONCHIAN_55'],layers:['donchian']},
    'Bober':{indicators:['CORE_KEMAD_MTR','CORE_PIVOT','CORE_DI','CORE_RANGE'],layers:['kemad','pivot','di','range']},
    'Волатильность':{indicators:['CORE_RANGE','CORE_ATR_MTR','CORE_MEDIAN_RATIO'],layers:['range','ratio','medianRatio']}
  };
  const allLayers=()=>[...new Set([...layerControls,...catalog.map(item=>item.layer)])];
  const semanticPrecision=id=>id==='CORE_VOLUME'?3
    :id==='CORE_DI'||id==='CORE_FLOW_RSI'||id==='CORE_FLOW_STOCHASTIC'?2
    :id==='CORE_OBV'?2
    :['CORE_RANGE','CORE_TR','CORE_MEDIANS','CORE_FLOW_ATR'].includes(id)?(pro?.getSymbol()?.pricePrecision??2):3;
  function setProfileSelection(value) {
    currentProfile=value;
    profilePicker.value=value;
  }
  function setHiddenLayers(hidden) {
    const values=hidden??allLayers();
    const fieldset=document.getElementById('layer-settings');
    fieldset.dataset.hidden=JSON.stringify(values);
    fieldset.querySelectorAll('input').forEach(input=>input.checked=!values.includes(input.value));
  }
  function profileTemplate(name,interval) {
    const definition=profileDefinitions[name]??profileDefinitions['Пользовательский'];
    const ids=[...new Set(['CORE_VOLUME',...definition.indicators])];
    const indicators=ids.map(id=>catalog.find(item=>item.id===id))
      .filter(item=>item&&item.timeframes.includes(interval)).map(item=>({name:item.id,visible:true}));
    const settings=structuredClone(appearance);
    for(const indicator of indicators) {
      const item=catalog.find(candidate=>candidate.id===indicator.name);
      if(!item.price) {
        const height=indicator.name==='CORE_VOLUME'?66:88;
        settings[indicator.name]={...settings[indicator.name],height:settings[indicator.name]?.height??height};
      }
    }
    return {profile:name,indicators,appearance:settings,styles:pro?.getChart().getStyles(),
      timezone:pro?.getTimezone()??'UTC',hiddenLayers:allLayers().filter(layer=>!definition.layers.includes(layer))};
  }
  function applyView(template,name) {
    if(!template)return;
    const interval=pro.getPeriod().text;
    const indicators=(template.indicators??[]).filter(indicator=>
      catalog.some(item=>item.id===indicator.name&&item.timeframes.includes(interval)));
    appearance=structuredClone(template.appearance??{});
    blockedIndicators.clear();
    pro.setIndicatorState(indicators);
    const chart=pro.getChart();
    if(template.styles)chart.setStyles(template.styles);
    applyTheme(chart);
    if(template.timezone)pro.setTimezone(template.timezone);
    setProfileSelection(name);
    setHiddenLayers(template.hiddenLayers);
    setAppearance();
    scheduleSave();
    afterPaint();
  }
  window.showHistory=async data=>{
    if(!pro)return;
    const overlayChanged=typeof data.signalOverlayEnabled==='boolean'&&signalOverlayEnabled!==data.signalOverlayEnabled;
    if(typeof data.signalOverlayEnabled==='boolean')signalOverlayEnabled=data.signalOverlayEnabled;
    if(overlayChanged&&stateScope(data)===scope)scheduleSave();
    prepared=data;
    const own=++epoch;
    if(data.loading) {
      accept(data,false);pro.getChart().applyNewData([],false);afterPaint();return;
    }
    const selected=symbols.find(item=>item.instrument===data.instrument&&item.product===data.product);
    if(selected&&Number.isInteger(data.pricePrecision))selected.pricePrecision=Math.max(0,Math.min(8,data.pricePrecision));
    if(pro.getPeriod().text!==data.interval||!same(data,pro.getSymbol(),pro.getPeriod())) {
      if(pro.getSymbol().instrument!==data.instrument||pro.getSymbol().product!==data.product)pro.setSymbol(selected);
      if(pro.getPeriod().text!==data.interval)pro.setPeriod(periods.find(period=>period.text===data.interval));
      applySymbolPrecision(data);return;
    }
    applySymbolPrecision(data);
    if(data.bars.length===0)pro.getChart().applyNewData([],false);
    await restore(data,own);
    const chart=pro.getChart(),previous=chart.getDataList(),visible=chart.getVisibleRange();
    const anchor=packet?.replay==='Off'&&data.replay==='Off'&&visible.to<previous.length
      ?previous[Math.max(0,Math.floor(visible.to)-1)]?.timestamp:null;
    replayDrawings(data);
    if(own!==epoch||!accept(data,false))return;
    subscriber=null;liveUpdates=0;pages=0;
    chart.applyNewData(data.bars,data.bars.length>0&&data.more);
    if(anchor!==null)chart.scrollToTimestamp(anchor,0);
    if(data.selectedSignalId&&Number.isFinite(data.selectedSignalTimestamp)) {
      if(lastFocusedSignalId!==data.selectedSignalId)chart.scrollToTimestamp(data.selectedSignalTimestamp,0);
      lastFocusedSignalId=data.selectedSignalId;
    } else lastFocusedSignalId=null;
    subscriber=row=>pro.getChart().updateData(row);afterPaint();
  };
  window.showHistoryLive=update=>{
    if(!packet||packet.replay!=='Off'||update.product!==packet.product||update.interval!==packet.interval)return;
    if(update.bar.timestamp>displayThrough)gaps.set('live-tail',{start:displayThrough,end:update.bar.timestamp,label:'Неполное покрытие до live'});
    document.getElementById('empty').hidden=true;hoveredBar=null;subscriber?.(update.bar);liveUpdates++;afterPaint();
    if(update.through!==null&&update.through!==undefined)displayThrough=Math.max(displayThrough,update.through);
  };
  window.showHistoryRecovered=update=>{
    if(!packet||packet.replay!=='Off'||update.product!==packet.product||update.interval!==packet.interval)return;
    hoveredBar=null;
    for(const bar of update.bars)subscriber?.(bar);
    gaps.delete('live-tail');
    for(const [key,gap] of gaps) {
      if(key==='live-tail'||gap.end<=update.start||gap.start>=update.end)continue;
      gaps.delete(key);
      if(gap.start<update.start)gaps.set(gap.start+'-'+update.start,{...gap,end:update.start});
      if(gap.end>update.end)gaps.set(update.end+'-'+gap.end,{...gap,start:update.end});
    }
    displayThrough=Math.max(displayThrough,update.through);
    for(const gap of update.gaps??[])gaps.set(gap.start+'-'+gap.end,gap);
    afterPaint();
  };
  function formatValue(value,id) {
    const precision=semanticPrecision(id),key=String(precision);
    let formatter=numberFormats.get(key);
    if(!formatter){formatter=new Intl.NumberFormat('ru-RU',{maximumFractionDigits:precision});numberFormats.set(key,formatter);}
    return formatter.format(value);
  }
  function updateLegend(bar=null) {
    if(!pro)return;
    const data=bar??hoveredBar??pro.getChart().getDataList().at(-1);
    const items=[];
    if(data)for(const state of pro.getIndicatorState()) {
      if(!state.visible)continue;
      const definition=catalog.find(item=>item.id===state.name);
      if(!definition)continue;
      definition.figures.forEach((figure,index)=>{
        const value=state.name==='CORE_VOLUME'?data.volume:data.core?.[figure.key];
        if(value===null||value===undefined||!Number.isFinite(Number(value)))return;
        const item=document.createElement('span');item.className='legend-item';item.setAttribute('role','listitem');
        const dot=document.createElement('i');dot.className='legend-dot';
        dot.style.backgroundColor=appearance[state.name]?.colors?.[index]??figure.color;
        const label=document.createElement('span');label.textContent=figure.title;
        const number=document.createElement('span');number.className='legend-value';number.textContent=formatValue(Number(value),state.name);
        item.append(dot,label,number);items.push(item);
      });
    }
    if(items.length)legend.replaceChildren(...items);
    else legend.textContent='Свечи и объём';
  }
  function applyTheme(chart) {
    chart.setStyles({
      grid:{horizontal:{color:'#1b232e'},vertical:{color:'#1b232e'}},
      separator:{size:1,color:'#26303d'},
      candle:{bar:{upColor:'#26A69A',downColor:'#EF5350',noChangeColor:'#8292A3',
        upBorderColor:'#26A69A',downBorderColor:'#EF5350',noChangeBorderColor:'#8292A3',
        upWickColor:'#26A69A',downWickColor:'#EF5350',noChangeWickColor:'#8292A3'},
        priceMark:{last:{text:{size:12,family:'Segoe UI',paddingLeft:6,paddingRight:8,paddingTop:3,paddingBottom:3,borderRadius:2}}},
        tooltip:{showRule:'none',text:{size:13,family:'Segoe UI',color:'#D4DDE7'}}},
      indicator:{tooltip:{showRule:'always',showName:true,showParams:false,icons:[],
        text:{size:11,family:'Segoe UI',color:'#8F9DAD',marginLeft:8,marginTop:3,marginRight:6,marginBottom:0}}},
      xAxis:{axisLine:{color:'#26303d'},tickLine:{color:'#26303d'},tickText:{size:12,family:'Segoe UI',color:'#9AA6B5'}},
      yAxis:{size:84,axisLine:{color:'#26303d'},tickLine:{color:'#26303d'},tickText:{size:12,family:'Segoe UI',color:'#9AA6B5',marginStart:6,marginEnd:6}}
    });
  }
  function applySymbolPrecision(data) {
    const symbol=symbols.find(item=>item.instrument===data.instrument&&item.product===data.product);
    if(!symbol)return;
    if(Number.isInteger(data.pricePrecision))symbol.pricePrecision=Math.max(0,Math.min(8,data.pricePrecision));
    const current=pro?.getSymbol();
    if(current?.instrument===data.instrument&&current?.product===data.product)
      pro.getChart().setPriceVolumePrecision(symbol.pricePrecision??2,symbol.volumePrecision??3);
  }
  const ru={
    honolulu:'Гонолулу',juneau:'Джуно',los_angeles:'Лос-Анджелес',chicago:'Чикаго',toronto:'Торонто',sao_paulo:'Сан-Паулу',
    london:'Лондон',berlin:'Берлин',bahrain:'Бахрейн',dubai:'Дубай',ashkhabad:'Ашхабад',almaty:'Алматы',bangkok:'Бангкок',
    shanghai:'Шанхай',tokyo:'Токио',sydney:'Сидней',norfolk:'Норфолк',
    indicator:'Индикаторы Core',main_indicator:'На графике цены',sub_indicator:'Отдельные панели',
    setting:'Настройки',timezone:'Часовой пояс',screenshot:'Снимок',full_screen:'Полный экран',exit_full_screen:'Выйти',
    save:'Сохранить',confirm:'Применить',cancel:'Отмена',utc:'UTC',
    symbol_search:'Поиск инструмента',symbol_code:'Инструмент',period:'Период',standard_deviation:'Стандартное отклонение',
    params_1:'Параметр 1',params_2:'Параметр 2',params_3:'Параметр 3',params_4:'Параметр 4',params_5:'Параметр 5',
    candle_type:'Вид графика',candle_solid:'Свечи',candle_stroke:'Полые свечи',candle_up_stroke:'Полые растущие',
    candle_down_stroke:'Полые падающие',ohlc:'Бары OHLC',area:'Область',last_price_show:'Последняя цена',
    high_price_show:'Максимум',low_price_show:'Минимум',indicator_last_value_show:'Последние значения индикаторов',
    price_axis_type:'Шкала цены',normal:'Линейная',percentage:'Процентная',log:'Логарифмическая',
    reverse_coordinate:'Обратная шкала',grid_show:'Сетка',restore_default:'Сбросить вид',
    horizontal_straight_line:'Горизонтальная прямая',horizontal_ray_line:'Горизонтальный луч',horizontal_segment:'Горизонтальный отрезок',
    vertical_straight_line:'Вертикальная прямая',vertical_ray_line:'Вертикальный луч',vertical_segment:'Вертикальный отрезок',
    straight_line:'Прямая',ray_line:'Луч',segment:'Отрезок',arrow:'Стрелка',price_line:'Ценовой луч',
    price_channel_line:'Ценовой канал',parallel_straight_line:'Параллельные прямые',fibonacci_line:'Уровни Фибоначчи',
    fibonacci_segment:'Отрезок Фибоначчи',fibonacci_circle:'Окружности Фибоначчи',fibonacci_spiral:'Спираль Фибоначчи',
    fibonacci_speed_resistance_fan:'Веер Фибоначчи',fibonacci_extension:'Расширение Фибоначчи',
    gann_box:'Квадрат Ганна',rect:'Прямоугольник',parallelogram:'Параллелограмм',circle:'Окружность',triangle:'Треугольник',
    three_waves:'Три волны',five_waves:'Пять волн',eight_waves:'Восемь волн',any_waves:'Волны',
    abcd:'ABCD',xabcd:'XABCD',weak_magnet:'Слабый магнит',strong_magnet:'Сильный магнит'
  };
  function send(message) { invokeCSharpAction(JSON.stringify(message)); }
  function error(message) {status.textContent='Ошибка: '+String(message).slice(0,200);send({kind:'error',message:String(message).slice(0,1000)});}
  window.addEventListener('error',event=>error(event.message));
  window.addEventListener('unhandledrejection',event=>error(event.reason?.message??event.reason));
  function request(kind,values={}) {
    const id=++nextId;
    return new Promise((resolve,reject)=>{
      const timer=setTimeout(()=>{pending.delete(id);reject(new Error('Истёк срок ответа локального моста'));},35000);
      pending.set(id,{resolve,reject,timer});send({kind,id,...values});
    });
  }
  window.historyReply=message=>{
    const waiter=pending.get(message.id);if(!waiter)return;
    pending.delete(message.id);clearTimeout(waiter.timer);
    if(message.error)waiter.reject(new Error(message.error));else waiter.resolve(message.data);
  };
  const same=(data,symbol,period)=>data.instrument===symbol.instrument&&data.product===symbol.product&&data.interval===period.text;
  const stateScope=data=>`${data.instrument}/${data.product}/${data.interval}/${data.replay==='Off'?'market':'replay'}`;
  const defaults=interval=>catalog.filter(d=>d.defaultEnabled&&d.timeframes.includes(interval)).map(d=>({name:d.id,visible:true}));
  function drawingChanged(event) {
    if(restoring)return false;
    if(event?.overlay?.id)drawingIds.add(event.overlay.id);
    scheduleSave();return false;
  }
  function capture() {
    const chart=pro.getChart();
    for(const id of drawingIds) {
      const drawing=chart.getOverlayById(id);
      if(drawing&&drawing.currentStep===-1) {
        const {name,groupId,lock,visible,points,styles,mode,extendData}=drawing;
        savedDrawings.set(id,{id,name,groupId,lock,visible,points,styles,mode,extendData});
      } else if(!drawing)savedDrawings.delete(id);
    }
    return {profile:currentProfile,profileVersion:2,indicators:pro.getIndicatorState().map(({name,visible,paneId})=>({name,visible:blockedIndicators.get(name)??visible,
      height:chart.getSize(paneId)?.height})),appearance,drawings:[...savedDrawings.values()],
      hiddenLayers:JSON.parse(document.getElementById('layer-settings').dataset.hidden??'[]'),
      styles:chart.getStyles(),timezone:pro.getTimezone(),barSpace:chart.getBarSpace(),signalOverlayEnabled};
  }
  async function save() {
    if(!pro||!scope||failedScopes.has(scope)||restoring||!active||packet?.replay==='Playing')return;
    const ownScope=scope, data=capture(), serialized=JSON.stringify(data);
    if(serialized===lastSaved)return;
    await request('saveState',{scope:ownScope,data});
    if(scope===ownScope){lastSaved=serialized;status.textContent='Вид сохранён локально';}
  }
  function scheduleSave() {clearTimeout(saveTimer);saveTimer=setTimeout(()=>save().catch(error),300);}
  function setAppearance() {
    const chart=pro.getChart();
    for(const indicator of pro.getIndicatorState()) {
      const item=appearance[indicator.name]??{};
      const height=item.collapsed?45:item.height;
      if(height&&!indicator.price)chart.setPaneOptions({id:indicator.paneId,height,minHeight:45});
      chart.overrideIndicator({name:indicator.name,figures:renderFigures.get(indicator.name).filter(f=>!item.hiddenKeys?.includes(f.key))},indicator.paneId);
    }
    fitPanes();
  }
  function fitPanes() {
    if(!pro)return;
    const chart=pro.getChart(),panes=pro.getIndicatorState().filter(i=>!i.price);
    if(!panes.length)return;
    const available=Math.max(1,document.getElementById('chart').clientHeight-62);
    const budget=panes.length>1?.36:.24;
    const maximum=Math.max(54,Math.floor(available*budget/panes.length));
    for(const pane of panes) {
      const current=chart.getSize(pane.paneId)?.height??64;
      const setting=appearance[pane.name]??{};
      const minHeight=setting.collapsed?45:54;
      const requested=setting.collapsed?45:setting.height??current;
      const height=Math.max(minHeight,Math.min(requested,maximum));
      if(Math.abs(height-current)>1)chart.setPaneOptions({id:pane.paneId,height,minHeight});
    }
  }
  async function restore(data,own) {
    const nextScope=stateScope(data);
    if(nextScope===scope)return;
    await save();
    let stored;
    try {stored=await request('loadState',{scope:nextScope});}
    catch(failure) {failedScopes.add(nextScope);error('Вид не прочитан; исходный файл сохранён: '+failure.message);}
    if(own!==epoch)return;
    restoring=true;
    try {
      const selectedProfile=profileDefinitions[stored?.profile]?stored.profile:currentProfile;
      const view=profileTemplate(selectedProfile,data.interval);
      const cleanDefaultMigration=stored?.profile==='Пользовательский'&&stored.profileVersion!==2;
      const existingProfile=!!stored?.profile&&!cleanDefaultMigration;
      scope=nextScope;appearance=stored?.appearance??{};savedDrawings.clear();drawingIds.clear();blockedIndicators.clear();
      if('selectedSignalId' in data) {
        signalOverlayEnabled=typeof stored?.signalOverlayEnabled==='boolean'?stored.signalOverlayEnabled:true;
        send({kind:'signalOverlay',enabled:signalOverlayEnabled});
      }
      const hiddenLayers=existingProfile?(stored.hiddenLayers??view.hiddenLayers):view.hiddenLayers;
      setProfileSelection(selectedProfile);setHiddenLayers(hiddenLayers);
      const chart=pro.getChart();chart.removeOverlay({groupId:'drawing_tools'});
      const indicators=existingProfile?(stored.indicators??view.indicators):view.indicators;
      pro.setIndicatorState(indicators.filter(indicator=>
        catalog.some(definition=>definition.id===indicator.name&&definition.timeframes.includes(data.interval))));
      for(const indicator of pro.getIndicatorState()) {
        const saved=stored?.indicators?.find(item=>item.name===indicator.name);
        const height=appearance[indicator.name]?.collapsed?45:saved?.height??appearance[indicator.name]?.height;
        if(height&&!indicator.price)chart.setPaneOptions({id:indicator.paneId,height,minHeight:45});
      }
      if(stored?.styles)chart.setStyles(stored.styles);
      applyTheme(chart);
      if(stored?.timezone)pro.setTimezone(stored.timezone);
      if(stored?.barSpace)chart.setBarSpace(stored.barSpace);
      for(const drawing of stored?.drawings??[]) {
        savedDrawings.set(drawing.id,drawing);
        if(data.replay!=='Off'&&drawing.points.some(p=>!Number.isFinite(p.timestamp)||p.timestamp>data.cut))continue;
        const id=chart.createOverlay({...drawing,groupId:'drawing_tools',onDrawEnd:drawingChanged,onPressedMoveEnd:drawingChanged,onRemoved:drawingChanged});
        if(id)drawingIds.add(id);
      }
      setAppearance();lastSaved=JSON.stringify(capture());
      if(!failedScopes.has(scope))status.textContent=stored?'Вид восстановлен локально':'Новый вид · настройки сохраняются локально';
    } finally {restoring=false;}
  }
  function replayDrawings(data) {
    if(data.replay==='Off')return;
    capture();restoring=true;
    try {
      pro.getChart().removeOverlay({groupId:'drawing_tools'});drawingIds.clear();
      for(const drawing of savedDrawings.values()) {
        if(drawing.points.some(p=>!Number.isFinite(p.timestamp)||p.timestamp>data.cut))continue;
        const id=pro.getChart().createOverlay({...drawing,groupId:'drawing_tools',onDrawEnd:drawingChanged,onPressedMoveEnd:drawingChanged,onRemoved:drawingChanged});
        if(id)drawingIds.add(id);
      }
    } finally {restoring=false;}
  }
  function accept(data,append) {
    if(data.revision<revision)return false;
    revision=data.revision;packet=data;
    if(!append){gaps.clear();overlays.clear();hoveredBar=null;}
    if(!append)displayThrough=data.cut;
    for(const gap of data.gaps??[])gaps.set(gap.start+'-'+gap.end,gap);
    for(const item of data.overlays??[])overlays.set(item.id,item);
    document.getElementById('empty').hidden=data.bars.length!==0;
    return true;
  }
  function report() {
    if(!pro||!packet)return;
    const chart=pro.getChart(),bars=chart.getDataList(),closed=bars.filter(b=>!b.preview);
    const signalOverlays=[...overlays.values()].filter(item=>item.layer==='signal');
    const visibleSignalOverlays=signalOverlays.filter(item=>signalOverlayEnabled
      &&(packet.replay==='Off'||item.start<=packet.cut)
      &&(packet.replay==='Off'||Math.min(item.end,packet.cut)>=item.start)).length;
    const state={kind:'metrics',sourceBars:packet.bars.length,bars:bars.length,first:bars[0]?.timestamp??null,last:bars.at(-1)?.timestamp??null,
      cut:packet.cut,interval:packet.interval,product:packet.product,replay:packet.replay,pages,liveUpdates,gaps:gaps.size,
      corePoints:closed.filter(b=>b.core?.kemad!==null&&b.core?.kemad!==undefined).length,
      futureRows:closed.filter(b=>b.timestamp>=packet.cut).length,overlays:overlays.size,
      visibleSignalOverlays,createdSignalOverlayInstances,signalOverlayEnabled,
      indicators:pro.getIndicatorState().map(i=>i.name),drawings:drawingIds.size,visible:chart.getVisibleRange()};
    diagnostics.textContent=`${packet.product} · ${packet.interval} · свечей ${bars.length} · страниц ${pages} · пробелов ${gaps.size} · ${packet.coreLabel}`;
    window.historyObservation=state;send(state);
  }
  function drawEvidence() {
    if(!pro||!packet)return;
    const chart=pro.getChart(),bars=chart.getDataList();
    chart.removeOverlay({groupId:'history-gaps'});chart.removeOverlay({groupId:'core-evidence'});
    createdSignalOverlayInstances=0;
    for(const gap of gaps.values()) {
      const following=bars.find(b=>b.timestamp>=gap.end);if(!following)continue;
      chart.createOverlay({name:'HISTORY_GAP',totalStep:2,groupId:'history-gaps',lock:true,
        points:[{timestamp:following.timestamp,value:following.high}],extendData:gap.label});
    }
    const hidden=new Set([...(packet.layers??[]),...JSON.parse(document.getElementById('layer-settings').dataset.hidden??'[]')]);
    for(const item of overlays.values()) {
      const signal=item.layer==='signal';
      if(signal&&!signalOverlayEnabled||!signal&&hidden.has(item.layer))continue;
      if(packet.replay!=='Off'&&item.start>packet.cut)continue;
      const end=packet.replay==='Off'?item.end:Math.min(item.end,packet.cut);
      if(end<item.start)continue;
      let points=[{timestamp:item.start,value:item.value}];
      if(item.kind==='zone')points=[
        {timestamp:item.start,value:item.lower},{timestamp:item.start,value:item.upper},
        {timestamp:end,value:item.upper},{timestamp:end,value:item.lower}];
      else if(item.kind==='line') {
        points.push({timestamp:end,value:item.value});
        if(item.lower!==null&&item.lower!==undefined&&item.upper!==null&&item.upper!==undefined)
          points.push({timestamp:item.start,value:item.lower},{timestamp:end,value:item.lower},
            {timestamp:item.start,value:item.upper},{timestamp:end,value:item.upper});
      }
      const id=chart.createOverlay({name:item.kind==='zone'?'CORE_ZONE':item.kind==='line'?'CORE_LEVEL':'CORE_EVENT',
        id:'core-'+item.id,groupId:'core-evidence',lock:true,points,
        extendData:item,onClick:()=>{send({kind:'cursor',text:item.label+' · '+item.value,timestamp:item.start,instrument:packet.instrument,product:packet.product,interval:packet.interval,cut:packet.cut});return false;}});
      if(signal&&id)createdSignalOverlayInstances++;
    }
    for(const item of pro.getIndicatorState()) {
      const definition=catalog.find(d=>d.id===item.name),hiddenLayer=definition&&definition.layer!=='volume'&&hidden.has(definition.layer);
      if(hiddenLayer) {
        if(!blockedIndicators.has(item.name))blockedIndicators.set(item.name,item.visible);
        chart.overrideIndicator({name:item.name,visible:false},item.paneId);
      } else if(blockedIndicators.has(item.name)) {
        chart.overrideIndicator({name:item.name,visible:blockedIndicators.get(item.name)},item.paneId);blockedIndicators.delete(item.name);
      }
    }
  }
  function afterPaint() {requestAnimationFrame(()=>requestAnimationFrame(()=>{
    fitPanes();drawEvidence();updateLegend();
    if(packet?.fitRevision>lastFitRevision&&pro.getChart().getDataList().length) {
      lastFitRevision=packet.fitRevision;window.fitHistory();
    }
    report();
  }));}
  const feed={
    canLoadMore:()=>packet?.more===true&&(!pro||pro.getChart().getDataList().length<100000),
    searchSymbols:async search=>symbols.filter(s=>(s.ticker+' '+s.name).toLowerCase().includes((search??'').toLowerCase())),
    async getHistoryKLineData(symbol,period,from,to,kind) {
      const own=kind==='select'?++epoch:epoch;
      try {
        if(kind==='older'&&pageBusy)return null;
        if(kind==='older'&&(!packet?.more||pro.getChart().getDataList().length>=100000))return [];
        let data;
        if(kind==='select'&&prepared&&same(prepared,symbol,period)){data=prepared;prepared=null;}
        else {if(kind==='older')pageBusy=true;data=await request(kind,{instrument:symbol.instrument,product:symbol.product,interval:period.text,before:kind==='older'?to:null});}
        if(own!==epoch||!same(data,symbol,period))return null;
        if(kind==='select'){await restore(data,own);pages=0;liveUpdates=0;}
        if(own!==epoch||!accept(data,kind==='older'))return null;
        if(kind==='older')pages++;
        afterPaint();return kind==='older'?data.bars.filter(b=>b.timestamp<to):data.bars;
      } finally {if(own===epoch)pageBusy=false;}
    },
    subscribe(symbol,period,callback){subscriber=callback;send({kind:'subscribed',product:symbol.product,interval:period.text});afterPaint();},
    unsubscribe(){subscriber=null;}
  };
  function register() {
    for(const definition of catalog) {
      ru[definition.id.toLowerCase()]=definition.name;
      const figures=definition.figures.map((figure,index)=>({key:figure.key,title:figure.title+': ',
        type:definition.id==='CORE_VOLUME'?'bar':'line',baseValue:definition.id==='CORE_VOLUME'?0:undefined,
        styles:data=>({color:appearance[definition.id]?.colors?.[index]??(definition.id==='CORE_VOLUME'
          ?data.current.kLineData?.close>=data.current.kLineData?.open?'#26A69A':'#EF5350':figure.color),size:appearance[definition.id]?.width??1.5})}));
      renderFigures.set(definition.id,figures);
      const activeSymbol=symbols.find(item=>item.instrument===prepared.instrument&&item.product===prepared.product);
      const compactBig=definition.id==='CORE_VOLUME'||definition.id==='CORE_OBV';
      klinecharts.registerIndicator({name:definition.id,shortName:definition.name,series:definition.price?'price':'normal',
        shouldFormatBigNumber:compactBig,
        precision:definition.price?(activeSymbol?.pricePrecision??2):definition.id==='CORE_VOLUME'?0:semanticPrecision(definition.id),
        calcParams:[],figures,
        createTooltipDataSource:()=>definition.price
          ?{name:'',calcParamsText:'',values:[],icons:[]}
          :{name:definition.name,calcParamsText:'',values:[],icons:[]},
        calc:list=>list.map(bar=>definition.id==='CORE_VOLUME'?{volume:bar.volume}:bar.core??{})});
    }
    klinechartspro.loadLocales('ru-RU',ru);
    klinecharts.registerLocale('ru-RU',{time:'Время',open:'Откр.',high:'Макс.',low:'Мин.',close:'Закр.',volume:'Объём',turnover:'Оборот',change:'Изменение'});
    klinecharts.registerOverlay({name:'HISTORY_GAP',totalStep:2,needDefaultPointFigure:false,needDefaultXAxisFigure:false,needDefaultYAxisFigure:false,
      createPointFigures:({coordinates,bounding})=>coordinates.length?[{type:'line',attrs:{coordinates:[{x:coordinates[0].x,y:0},{x:coordinates[0].x,y:bounding.height}]},
        styles:{color:'#de7c87',size:1,style:'dashed'},ignoreEvent:true}]:[]});
    klinecharts.registerOverlay({name:'CORE_LEVEL',totalStep:3,needDefaultPointFigure:false,needDefaultXAxisFigure:false,needDefaultYAxisFigure:false,
      createPointFigures:({coordinates,overlay})=>{
        const figures=[];for(let i=0;i+1<coordinates.length;i+=2)figures.push({type:'line',attrs:{coordinates:[coordinates[i],coordinates[i+1]]},
          styles:{color:overlay.extendData.color,size:i===0?1.5:1,style:'dashed'}});
        return figures;
      }});
    klinecharts.registerOverlay({name:'CORE_ZONE',totalStep:5,needDefaultPointFigure:false,needDefaultXAxisFigure:false,needDefaultYAxisFigure:false,
      createPointFigures:({coordinates,overlay})=>coordinates.length>=4?[{type:'polygon',attrs:{coordinates:coordinates.slice(0,4)},
        styles:{color:overlay.extendData.color==='#de7c87'?'rgba(222,124,135,0.12)':'rgba(99,188,154,0.12)',
          borderColor:overlay.extendData.color,style:'fill'}}]:[]});
    klinecharts.registerOverlay({name:'CORE_EVENT',totalStep:2,needDefaultPointFigure:false,needDefaultXAxisFigure:false,needDefaultYAxisFigure:false,
      createPointFigures:({coordinates,overlay})=>{
        if(!coordinates.length)return [];
        const p=coordinates[0],color=overlay.extendData.color;
        const figures=overlay.extendData.kind==='exit'?[{type:'polygon',attrs:{coordinates:[{x:p.x,y:p.y-5},{x:p.x+5,y:p.y},{x:p.x,y:p.y+5},{x:p.x-5,y:p.y}]},
          styles:{color,borderColor:color,style:'stroke'}}]:[{type:'circle',attrs:{x:p.x,y:p.y,r:4},styles:{color,borderColor:color,style:'fill'}}];
        if(['swings','structureEvents','signal'].includes(overlay.extendData.layer))figures.push({type:'text',
          attrs:{x:p.x+5,y:p.y-5,text:overlay.extendData.label.split(' · ')[0],align:'left',baseline:'bottom'},
          styles:{color,size:10,backgroundColor:'transparent',borderColor:'transparent',borderSize:0,paddingLeft:0,paddingRight:0,paddingTop:0,paddingBottom:0}});
        return figures;
      }});
  }
  function buildCatalog() {
    const host=document.getElementById('catalog-items');host.replaceChildren();
    const selected=pro.getIndicatorState();
    for(const definition of catalog) {
      const item=selected.find(i=>i.name===definition.id),row=document.createElement('details'),summary=document.createElement('summary');
      summary.textContent=definition.name+(item?' ✓':'');row.append(summary);
      const note=document.createElement('p');
      const known=pro.getChart().getDataList().some(b=>definition.figures.some(f=>b.core?.[f.key]!==null&&b.core?.[f.key]!==undefined));
      note.textContent=`TF: ${definition.timeframes.join(', ')} · ${definition.source} · ${known||definition.id==='CORE_VOLUME'?'данные доступны':'нет значений: несовместимый TF, прогрев или отсутствующий источник'}`;
      row.append(note);
      const label=document.createElement('label'),toggle=document.createElement('input');toggle.type='checkbox';toggle.checked=!!item;
      toggle.disabled=!definition.timeframes.includes(packet.interval);
      label.append(toggle,document.createTextNode(' Включить'));row.append(label);
      toggle.onchange=()=>{
        let state=pro.getIndicatorState();state=state.filter(i=>i.name!==definition.id);
        if(toggle.checked)state.push({name:definition.id,visible:true});
        setProfileSelection('Пользовательский');pro.setIndicatorState(state);setAppearance();scheduleSave();afterPaint();buildCatalog();
      };
      definition.figures.forEach((figure,index)=>{
        const field=document.createElement('label'),color=document.createElement('input');color.type='color';color.value=appearance[definition.id]?.colors?.[index]??figure.color;
        field.append(document.createTextNode(figure.title+' '),color);row.append(field);
        const visible=document.createElement('input');visible.type='checkbox';visible.checked=!appearance[definition.id]?.hiddenKeys?.includes(figure.key);
        field.prepend(visible);
        visible.onchange=()=>{const settings=appearance[definition.id]??={};settings.hiddenKeys??=[];settings.hiddenKeys=settings.hiddenKeys.filter(key=>key!==figure.key);
          if(!visible.checked)settings.hiddenKeys.push(figure.key);setAppearance();scheduleSave();};
        color.oninput=()=>{const settings=appearance[definition.id]??={};settings.colors??=definition.figures.map(f=>f.color);settings.colors[index]=color.value;setAppearance();scheduleSave();};
      });
      let collapseControl=null;
      for(const [key,title,min,max,value] of [['width','Толщина линии',1,5,1.5],...(!definition.price?[['height','Высота панели',45,400,80]]:[])]) {
        const label=document.createElement('label'),input=document.createElement('input');input.type='number';input.min=min;input.max=max;input.step=key==='width'?0.5:1;input.value=appearance[definition.id]?.[key]??value;
        label.append(document.createTextNode(title+' '),input);row.append(label);
        input.onchange=()=>{const number=Number(input.value);if(!Number.isFinite(number)||number<min||number>max)return;const settings=appearance[definition.id]??={};settings[key]=number;
          if(key==='height'){settings.collapsed=false;if(collapseControl)collapseControl.checked=false;}setAppearance();scheduleSave();};
      }
      if(item&&!definition.price) {
        const label=document.createElement('label');collapseControl=document.createElement('input');collapseControl.type='checkbox';collapseControl.checked=!!appearance[definition.id]?.collapsed;
        label.append(collapseControl,document.createTextNode(' Свернуть панель'));row.append(label);
        collapseControl.onchange=()=>{const settings=appearance[definition.id]??={};
          if(collapseControl.checked){const current=pro.getChart().getSize(item.paneId)?.height??0;if(current>45)settings.height=current;else settings.height??=80;}
          settings.collapsed=collapseControl.checked;setAppearance();scheduleSave();};
      }
      host.append(row);
    }
  }
  window.startHistory=async config=>{
    symbols=config.symbols;catalog=config.catalog;periods=config.periods??[
      {multiplier:1,timespan:'hour',text:'1h'},{multiplier:4,timespan:'hour',text:'4h'},{multiplier:1,timespan:'day',text:'1d'},
      {multiplier:1,timespan:'week',text:'1w'},{multiplier:1,timespan:'month',text:'1M'}];
    prepared=config.snapshot;
    const activeSymbol=symbols.find(item=>item.instrument===prepared.instrument&&item.product===prepared.product);
    if(activeSymbol){activeSymbol.pricePrecision=prepared.pricePrecision??activeSymbol.pricePrecision??2;activeSymbol.volumePrecision=3;}
    setProfileSelection(currentProfile);register();
    pro=new klinechartspro.KLineChartPro({container:document.getElementById('chart'),theme:'dark',locale:'ru-RU',timezone:'UTC',
      watermark:'',drawingBarVisible:true,periods,indicatorCatalog:catalog,
      symbol:activeSymbol,period:periods.find(p=>p.text===prepared.interval),
      mainIndicators:catalog.filter(d=>d.price&&d.defaultEnabled&&d.timeframes.includes(prepared.interval)).map(d=>d.id),
      subIndicators:catalog.filter(d=>!d.price&&d.defaultEnabled&&d.timeframes.includes(prepared.interval)).map(d=>d.id),
      onDrawingCreated:id=>drawingIds.add(id),onDrawingChanged:drawingChanged,datafeed:feed});
    const chart=pro.getChart();chart.setBarSpace(6);chart.setOffsetRightDistance(42);applyTheme(chart);
    chart.setPriceVolumePrecision(activeSymbol?.pricePrecision??2,activeSymbol?.volumePrecision??3);
    document.fonts.ready.then(()=>{chart.resize();fitPanes();});
    chart.subscribeAction(klinecharts.ActionType.OnCrosshairChange,data=>{
      hoveredBar=data.kLineData??null;updateLegend();
      if(data.kLineData?.exact&&packet)send({kind:'cursor',text:data.kLineData.exact,timestamp:data.kLineData.timestamp,instrument:packet.instrument,product:packet.product,interval:packet.interval,cut:packet.cut});
    });
    new ResizeObserver(()=>{chart.resize();fitPanes();}).observe(document.getElementById('chart'));
    document.getElementById('catalog-toggle').onclick=()=>{buildCatalog();document.getElementById('catalog').showModal();};
    document.getElementById('catalog-close').onclick=()=>document.getElementById('catalog').close();
    profilePicker.onchange=()=>{
      const name=profilePicker.value;
      applyView(profileTemplate(name,pro.getPeriod().text),name);
    };
    try {
      const templateState=await request('loadState',{scope:'templates'});Object.assign(templates,templateState?.items??{});
    } catch(failure) {templatesWritable=false;error('Шаблоны не прочитаны; исходный файл сохранён: '+failure.message);}
    templateOptions();
    document.getElementById('save-template').onclick=async()=>{
      if(!templatesWritable){status.textContent='Сохранение недоступно: файл шаблонов не прочитан';return;}
      const name=document.getElementById('template-name').value.trim();if(!name||name.length>80){status.textContent='Имя шаблона: 1–80 символов';return;}
      if(!(name in templates)&&Object.keys(templates).length>=20){status.textContent='Доступно до 20 шаблонов';return;}
      const {indicators,appearance,styles,timezone,hiddenLayers,profile}=capture();
      templates[name]={indicators,appearance,styles,timezone,hiddenLayers,profile};
      await request('saveState',{scope:'templates',data:{items:templates}});templateOptions();status.textContent='Шаблон сохранён';
    };
    document.getElementById('apply-template').onclick=()=>{
      const template=templates[document.getElementById('templates').value];
      if(template)applyView(template,template.profile??'Пользовательский');
    };
    document.getElementById('layer-settings').onchange=()=>{
      const hidden=[...document.querySelectorAll('#layer-settings input:not(:checked)')].map(input=>input.value);
      setProfileSelection('Пользовательский');setHiddenLayers(hidden);afterPaint();scheduleSave();
    };
    document.addEventListener('pointerup',()=>{scheduleSave();afterPaint();},{passive:true});
    document.addEventListener('keyup',scheduleSave,{passive:true});
  };
  function templateOptions() {
    const select=document.getElementById('templates');select.replaceChildren();
    for(const name of Object.keys(templates)){const option=document.createElement('option');option.value=name;option.textContent=name;select.append(option);}
  }
  window.setHistoryLog=value=>{pro?.getChart().setStyles({yAxis:{type:value?'log':'normal'}});scheduleSave();};
  window.fitHistory=()=>{
    const chart=pro?.getChart();if(!chart)return;
    chart.setOffsetRightDistance(24);chart.setBarSpace(Math.max(.5,(chart.getSize('candle_pane','main').width-48)/Math.max(1,chart.getDataList().length)));
    chart.scrollToRealTime();afterPaint();
  };
  window.collectHistoryState=()=>pro&&scope&&active&&!failedScopes.has(scope)?JSON.stringify({scope,data:capture()}):null;
  window.setHistoryActive=async value=>{if(!value)await save();active=value;};
  send({kind:'ready'});
})();
