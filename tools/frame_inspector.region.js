// Match FrameArchive.InspectRegion without expanding a full frame or contacting a live game.
async function inspectRegion(f,bounds,rows,read,valid=()=>true,limit=32){
 const r=f.viewport, {x,y,width,height}=bounds;
 const cx=2*x+width-1,cy=2*y+height-1;
 const owner=new Int32Array(width),objects=new Map(),controls=new Map();
 let objectPixels=0,uiPixels=0,unassigned=0;
 function addHit(table,key,px,py){
  let hit=table.get(key);
  if(!hit){
   hit={left:px,top:py,right:px,bottom:py,nearest:Infinity,point:{x:px,y:py,count:0}};
   table.set(key,hit);
  }
  ++hit.point.count;
  hit.left=Math.min(hit.left,px);hit.right=Math.max(hit.right,px);hit.bottom=py;
  const d=(2*px-cx)**2+(2*py-cy)**2;
  if(d<hit.nearest){hit.nearest=d;hit.point.x=px;hit.point.y=py;}
 }
 let loaded=-1,buf,maskOffset;
 const from=Math.max(r.x,x),to=Math.min(r.x+r.width,x+width);
 for(let py=y;py<y+height;py++){
  const v=py-r.y,inRow=from<to && v>=0 && v<r.height;
  if(inRow && loaded!==Math.floor(v/rows)){
   loaded=Math.floor(v/rows);
   buf=await read(f,loaded);
   if(!valid())return null;
   maskOffset=24*r.width*Math.min(rows,r.height-loaded*rows);
  }
  owner.fill(-1);
  for(let i=f.ui.length-1;i>=0;i--){
   const b=f.ui[i];
   if(py<b.y||py>=b.y+b.height)continue;
   const left=Math.max(x,b.x),right=Math.min(x+width,b.x+b.width);
   if(right>left)owner.fill(i,left-x,right-x);
  }
  for(let px=x;px<x+width;px++){
   const index=owner[px-x],inside=inRow&&px>=from&&px<to;
   const at=v%rows*r.width+px-r.x,off=at*24;
   const covered=inside&&buf.getUint32(off+12,true)!==0;
   if(f.mask?inside&&!covered&&buf.getUint8(maskOffset+at):index>=0){
    ++uiPixels;addHit(controls,index,px,py);
   }else if(covered){
    const id=buf.getUint32(off,true);
    if(id){++objectPixels;addHit(objects,id,px,py);}
    else ++unassigned;
   }
  }
 }
 function hits(table,describe){
  return Array.from(table).sort(([a,h],[b,k])=>k.point.count-h.point.count||a-b)
   .slice(0,limit).map(([id,h])=>({...describe(id),point:h.point,
    visible:{x:h.left,y:h.top,width:h.right-h.left+1,height:h.bottom-h.top+1}}));
 }
 function object(id){
  const field=k=>typeof f.objects[id]?.[k]==="string"?f.objects[id][k]:null;
  return {id,entity:field("entity"),kind:field("kind"),state:field("state")};
 }
 return {bounds,objectPixels,uiPixels,background:width*height-objectPixels-uiPixels-unassigned,unassigned,
  totalObjects:objects.size,totalControls:controls.size,objects:hits(objects,object),
  controls:hits(controls,index=>({index,name:index<0?"hud":f.ui[index].name}))};
}
