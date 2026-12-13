function humSide(el,g){
  const W='#f4f4f4',K='#141414',WR=6.8,FX=29.2,RX=-22.2,WY=-1.4;
  el('path',{d:'M-36,-16 L-13,-22 L17.5,-22 L19.5,-15 L35.5,-12.5 L36.5,-5 A8.2,8.2 0 0 0 21,-1.5 L-14,-1.5 A8.2,8.2 0 0 0 -29.6,-5 L-36,-5 Z',fill:W,stroke:K,'stroke-width':0.8},g);
  el('path',{d:'M-7,-20.3 L1.8,-20.3 L1.8,-14.5 L-7,-14.5 Z M7,-20.3 L15,-20.3 L15,-14.5 L7,-14.5 Z',fill:K},g);
  el('path',{d:'M-11,-20.3 L-13,-20.3 L-23.6,-17.5 L-23.6,-14.5 L-11,-14.5 Z',fill:K},g);
  el('line',{x1:18.2,y1:-21.2,x2:19.6,y2:-15.6,stroke:K,'stroke-width':0.8},g);
  for(const x of [FX,RX]){ el('circle',{cx:x,cy:WY,r:WR,fill:W,stroke:K,'stroke-width':0.8},g);
    for(let i=0;i<16;i++){const a=i*Math.PI/8,c=Math.cos(a),s=Math.sin(a);el('line',{x1:x+c*WR*0.8,y1:WY+s*WR*0.8,x2:x+c*WR,y2:WY+s*WR,stroke:K,'stroke-width':0.6},g);}
    el('circle',{cx:x,cy:WY,r:WR*0.6,fill:'none',stroke:K,'stroke-width':0.6},g); el('circle',{cx:x,cy:WY,r:WR*0.23,fill:K},g); }
  el('polygon',{points:'41,-12 47,-7 41,-2',fill:W},g);
}
function humRear(el,g){
  const W='#f4f4f4',K='#141414',tw=0.55;
  for(const x of [-20.3,14.9]){
    el('rect',{x:x,y:-7,width:5.4,height:13.5,rx:1.8,fill:W,stroke:K,'stroke-width':0.8},g);
    const a=x+1,b=x+4.4; for(let y=-6.1;y+2.5<=6;y+=2.5){ el('line',{x1:a,y1:y,x2:b,y2:y+2.5,stroke:K,'stroke-width':tw},g); el('line',{x1:b,y1:y,x2:a,y2:y+2.5,stroke:K,'stroke-width':tw},g); }
  }
  el('path',{d:'M-19.5,-2 L-19.5,-20 L-17.5,-22 L17.5,-22 L19.5,-20 L19.5,-2 Z',fill:W,stroke:K,'stroke-width':0.8},g);
  el('rect',{x:-13.5,y:-19.5,width:27,height:6,fill:K},g);
  el('rect',{x:-17.3,y:-10,width:3.5,height:3,fill:K},g);el('rect',{x:13.8,y:-10,width:3.5,height:3,fill:K},g);
  el('line',{x1:-19.5,y1:-4,x2:19.5,y2:-4,stroke:K,'stroke-width':0.8},g);
}
