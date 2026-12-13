const OX=590,OY=525,SC=10.45;
function vec(el,g,ov){
  const W='#f4f4f4',K='#141414',T='#5c5c5c',f=ov?'rgba(0,255,255,0.30)':W,s=ov?'#f0f':K,sw=ov?0.15:0.8,k=ov?'rgba(255,0,255,0.6)':K;
  // cargo module: lifted box with sloped corners, thin gap above the chassis
  el('path',{d:'M-32,-29.6 L0.4,-29.6 L3,-27 L3,-10.2 L-32.9,-10.2 L-37.7,-13.2 L-35.5,-26.1 Z',fill:f,stroke:s,'stroke-width':sw},g);
  // cab and chassis with wheel arches
  el('path',{d:'M3.9,-23.4 L16.8,-23.4 L20.1,-14.9 L28.8,-12.2 L30,-3.9 L28.1,-3.9 A8.4,8.4 0 0 0 12.4,-1.5 L-12.4,-1.5 A8.4,8.4 0 0 0 -28.1,-3.9 L-28.6,-3.3 L-29.5,-3.3 L-29.5,-6.4 L-31.5,-6.4 L-31.5,-9.3 L3.9,-9.3 Z',fill:f,stroke:s,'stroke-width':sw},g);
  el('path',{d:'M7.4,-21.3 L15.3,-21.3 L17.4,-14.3 L7.4,-14.3 Z',fill:k},g);
  el('path',{d:'M20.9,-13.2 L24.6,-12.3 L24.6,-9.9 L21.5,-9.9 Z',fill:k},g);
  // bumper
  el('rect',{x:29.8,y:-6.6,width:3,height:3.6,rx:0.4,fill:f,stroke:s,'stroke-width':sw},g);
  // chunky tyres: white with the body's thin outline, tread blocks, rim ring, hub
  for(const x of [-20.7,20.7]){
    if(ov){el('circle',{cx:x,cy:0,r:6.9,fill:'none',stroke:'#0f0','stroke-width':0.2},g);continue;}
    el('circle',{cx:x,cy:0,r:6.9,fill:W,stroke:K,'stroke-width':0.8},g);
    for(let i=0;i<16;i++){const a=i*Math.PI/8,c=Math.cos(a),s2=Math.sin(a);el('line',{x1:x+c*5.5,y1:s2*5.5,x2:x+c*6.9,y2:s2*6.9,stroke:K,'stroke-width':0.6},g);}
    el('circle',{cx:x,cy:0,r:4.1,fill:'none',stroke:K,'stroke-width':0.6},g);
    el('circle',{cx:x,cy:0,r:1.6,fill:K},g);
  }
}
window.vec=vec;
