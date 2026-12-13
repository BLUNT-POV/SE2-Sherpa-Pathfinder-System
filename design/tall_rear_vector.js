const ROX=245.5,ROY=512,RSC=11;
function vecr(el,g,ov){
  const W='#f4f4f4',K='#141414',T='#5c5c5c',L='#9a9a9a',f=ov?'rgba(0,255,255,0.30)':W,s=ov?'#f0f':K,sw=ov?0.12:0.8,k=ov?'rgba(255,0,255,0.7)':K,tw=ov?0.12:0.55;
  const g0=g; g=el('g',{transform:'translate(0,-3.5)'},g0);
  // chunky tyres: white, thin outline, X tread
  for(const x of [-22.4,14.8]){
    el('rect',{x:x,y:-6.9,width:7.6,height:13.8,rx:2.2,fill:ov?'none':W,stroke:ov?'#0f0':K,'stroke-width':ov?0.15:0.8},g);
    const a=x+1.4,b=x+6.2; for(let y=-5.2;y<4.4;y+=2.6){ el('line',{x1:a,y1:y,x2:b,y2:y+2.6,stroke:K,'stroke-width':tw},g); el('line',{x1:b,y1:y,x2:a,y2:y+2.6,stroke:K,'stroke-width':tw},g); }
  }
  // dark underside: axle tube, differential housing, spring posts
  el('rect',{x:-15,y:-1.1,width:30,height:2.2,rx:0.6,fill:k},g);
  el('path',{d:'M-4.6,0.2 Q-4.6,-2.8 0,-2.8 Q4.6,-2.8 4.6,0.2 Q4.6,3.2 0,3.2 Q-4.6,3.2 -4.6,0.2 Z',fill:k},g);
  el('circle',{cx:0,cy:0.2,r:1.3,fill:'none',stroke:'#8a8a8a','stroke-width':0.5},g);
  for(const x of [-11.3,11.3]) el('rect',{x:x-1.3,y:-7.6,width:2.6,height:7,rx:0.5,fill:k},g);
  g=g0;
  // bumper with seams, tail lights, hitch
  el('path',{d:'M-22.2,-12.9 L22.2,-12.9 L22.2,-8.8 L13.8,-6.9 L-13.8,-6.9 L-22.2,-8.8 Z',fill:f,stroke:s,'stroke-width':sw},g);
  for(const x of [-11,10.9]) el('line',{x1:x,y1:-12.9,x2:x,y2:-7.1,stroke:k,'stroke-width':tw},g);
  el('rect',{x:-20.2,y:-12,width:7,height:2.7,rx:0.5,fill:k},g);
  el('rect',{x:13.5,y:-12,width:7,height:2.7,rx:0.5,fill:k},g);
  el('rect',{x:-1.9,y:-12.4,width:3.6,height:2.8,rx:0.6,fill:'none',stroke:k,'stroke-width':tw},g);
  el('path',{d:'M-0.6,-11.6 L0.6,-11.6 L0.6,-8.6 Q0,-7.8 -0.6,-8.6 Z',fill:k},g);
  // box with sloped top corners and one panel line
  el('path',{d:'M-22.2,-43.3 L-19.2,-46.3 L19.2,-46.3 L22.2,-43.3 L22.2,-13.6 L-22.2,-13.6 Z',fill:f,stroke:s,'stroke-width':sw},g);
  el('line',{x1:-22.2,y1:-18.8,x2:22.2,y2:-18.8,stroke:k,'stroke-width':tw},g);
}
window.vecr=vecr;
