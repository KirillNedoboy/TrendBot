'use strict';
const host=document.getElementById('chart');
const status=document.getElementById('status');
const renderer=new URLSearchParams(location.search).get('renderer');
let chart=null, bars=[], saved=new Map(), olderCallback=null, loadingOlder=false, moreOlder=true;
const series=[];
const groups=[
 {name:'PRICE',pane:0,keys:[['d55u','#8aa9cc'],['d55l','#8aa9cc'],['kemad','#d3aa68'],['ku','#806a49'],['kl','#806a49'],['pivot','#64b49b']]},
 {name:'VOLUME',pane:1,keys:[['volume','#64b49b']]},
 {name:'OBV / HMA',pane:2,keys:[['obv','#8aa9cc'],['hma','#d3aa68']]},
 {name:'DI + / −',pane:3,keys:[['dp','#64b49b'],['dm','#dc7b83']]},
 {name:'ATR / MTR',pane:4,keys:[['atr','#8aa9cc'],['mtr','#d3aa68']]}
];
function send(message){invokeCSharpAction(JSON.stringify(message));}
function fail(error){status.textContent='Ошибка chart probe: '+String(error);send({kind:'error',message:String(error)});}
window.addEventListener('error',event=>fail(event.message));
function setSaved(data){bars=data.bars;saved=new Map(bars.map(b=>[b.timestamp,b.saved]));moreOlder=data.canLoadOlder;}
function nextPaint(){return new Promise(resolve=>requestAnimationFrame(()=>requestAnimationFrame(resolve)));}
function needOlder(){if(!loadingOlder&&moreOlder){loadingOlder=true;send({kind:'needOlder',before:bars[0].timestamp});}}

function createKline(data){
 chart=klinecharts.init(host,{timezone:'UTC',locale:'en-US',styles:'dark',layout:{barSpaceLimit:{min:.25,max:40},pane:{minHeight:55,dragEnabled:true}}});
 for(const group of groups){
  const name='TB_SAVED_'+group.pane;
  klinecharts.registerIndicator({name,shortName:group.name,series:group.pane===0?'price':'normal',precision:6,
   figures:group.keys.map(([key,color])=>({key,title:key+': ',type:group.pane===1?'bar':'line',baseValue:group.pane===1?0:undefined,styles:()=>({color,size:1})})),
   calc:list=>list.map(bar=>saved.get(bar.timestamp)??{})});
  const id=chart.createIndicator({name,...(group.pane===0?{paneId:'candle_pane'}:{})},true);
  const indicator=chart.getIndicators({id})[0];
  if(group.pane!==0)chart.setPaneOptions({id:indicator.paneId,height:105,minHeight:55,dragEnabled:true});
 }
 chart.setDataLoader({getBars:({type,callback})=>{
  if(type==='init'){callback(bars,{forward:moreOlder,backward:false});return;}
  if(type==='forward'){olderCallback=callback;needOlder();return;}
  callback([],{forward:moreOlder,backward:false});
 }});
 chart.setSymbol({ticker:data.symbol,pricePrecision:4,volumePrecision:2});
 chart.setPeriod({type:data.timeframe==='30m'?'minute':'hour',span:data.timeframe==='30m'?30:1});
 chart.setBarSpace(5);
 const overlays=klinecharts.getSupportedOverlays();
 document.getElementById('line').disabled=!overlays.includes('horizontalStraightLine');
 document.getElementById('trend').disabled=!overlays.includes('segment');
 document.getElementById('line').onclick=()=>chart.createOverlay('horizontalStraightLine');
 document.getElementById('trend').onclick=()=>chart.createOverlay('segment');
 document.getElementById('fit').onclick=()=>{chart.setBarSpace(Math.max(.25,(host.clientWidth-90)/bars.length));chart.scrollToRealTime();};
 new ResizeObserver(()=>chart.resize()).observe(host);
 return {overlays,panes:chart.getPaneOptions().length};
}
function fillLightweight(){
 const candles=bars.map(b=>({time:b.timestamp/1000,open:b.open,high:b.high,low:b.low,close:b.close}));
 series[0].setData(candles);
 let index=1;
 for(const group of groups)for(const [key] of group.keys){
  const points=bars.filter(b=>Number.isFinite(b.saved[key])).map(b=>({time:b.timestamp/1000,value:b.saved[key]}));
  series[index++].setData(points);
 }
}
function createLightweight(){
 chart=LightweightCharts.createChart(host,{autoSize:true,layout:{background:{color:'#10161d'},textColor:'#9ba8b8',attributionLogo:true,panes:{enableResize:true,separatorColor:'#303945'}},grid:{vertLines:{color:'#25303b'},horzLines:{color:'#25303b'}},timeScale:{timeVisible:true,secondsVisible:false},rightPriceScale:{borderColor:'#303945'}});
 series.push(chart.addSeries(LightweightCharts.CandlestickSeries,{upColor:'#64b49b',downColor:'#dc7b83',wickUpColor:'#64b49b',wickDownColor:'#dc7b83',borderVisible:false}));
 for(const group of groups)for(const [key,color] of group.keys){
  series.push(chart.addSeries(group.pane===1?LightweightCharts.HistogramSeries:LightweightCharts.LineSeries,
   {color,lineWidth:1,priceLineVisible:false,lastValueVisible:false,title:key},group.pane));
 }
 fillLightweight();
 chart.timeScale().fitContent();
 chart.timeScale().subscribeVisibleLogicalRangeChange(range=>{if(range&&range.from<0)needOlder();});
 document.getElementById('line').disabled=true;
 document.getElementById('trend').disabled=true;
 document.getElementById('fit').onclick=()=>chart.timeScale().fitContent();
 return {panes:chart.panes().length,drawingTools:'not built in'};
}
window.loadSaved=async data=>{
 try{
  setSaved(data);
  const start=performance.now();
  const capabilities=renderer==='kline'?createKline(data):createLightweight();
  const schedulingMs=performance.now()-start;
  await nextPaint();
  status.textContent=`${renderer} · ${bars.length} реальных закрытых свечей · панели из Core · drag/zoom/crosshair`;
  send({kind:'metrics',renderer,candles:bars.length,schedulingMs,readyAfterTwoFramesMs:performance.now()-start,
   heapBytes:performance.memory?.usedJSHeapSize??null,capabilities});
 }catch(error){fail(error);}
};
window.prependSaved=async data=>{
 try{
  const before=bars[0].timestamp;
  const previousRange=renderer==='lightweight'?chart.timeScale().getVisibleRange():null;
  setSaved(data);
  const older=bars.filter(b=>b.timestamp<before);
  moreOlder=data.canLoadOlder;
  if(renderer==='kline'){
   const callback=olderCallback;olderCallback=null;
   if(callback)callback(older,{forward:moreOlder,backward:false});
  }else{
   fillLightweight();
   if(previousRange)chart.timeScale().setVisibleRange(previousRange);
  }
  loadingOlder=false;
  await nextPaint();
  send({kind:'page',candles:bars.length,added:older.length,moreOlder});
 }catch(error){loadingOlder=false;fail(error);}
};
const library=document.createElement('script');
library.src=renderer==='kline'?'vendor/klinecharts-10.1.1.min.js':'vendor/lightweight-charts-5.3.0.js';
library.onload=()=>send({kind:'ready'});
library.onerror=()=>fail('Локальная библиотека недоступна');
document.head.append(library);
