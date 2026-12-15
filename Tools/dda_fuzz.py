# Python-порт VT_Trace (Assets/_Project/Shaders/VoxelDDATraversal.hlsl) + фаззинг против перебора.
# Держать в синхроне с HLSL. Запуск: python Tools/dda_fuzz.py <число_случаев> <seed> [degen]
# degen — включить вырожденные лучи (по рёбрам вокселей; расхождения там ожидаемы).
import random, math, sys
BIAS=1e-3
def floor3(p): return [math.floor(c) for c in p]
def clampi(v,lo,hi): return [max(l,min(h,x)) for x,l,h in zip(v,lo,hi)]
def min_axis(t): return (0 if t[0]<t[2] else 2) if t[0]<t[1] else (1 if t[1]<t[2] else 2)
def major_axis(d):
    a=[abs(x) for x in d]; return 0 if a[0]>=a[1] and a[0]>=a[2] else (1 if a[1]>=a[2] else 2)
def cell_at(ro, rd, t):
    # точка чуть дальше вдоль луча: сдвиг 1e-4 вокселя по главной оси
    eps=1e-4/max(abs(d) for d in rd)
    return [math.floor(o+d*(t+eps)) for o,d in zip(ro,rd)]
def trace(solid, bricks, bdims, ro, rd, bmin, bmax, tmin, tmax):
    rd=[(1 if d>=0 else -1)*max(abs(d),1e-8) for d in rd]
    inv=[1/d for d in rd]; step=[1 if d>=0 else -1 for d in rd]; spos=[max(s,0) for s in step]
    bmin=[max(x,0) for x in bmin]; bmax=[min(x,b*8) for x,b in zip(bmax,bdims)]
    t0=[(a-o)*i for a,o,i in zip(bmin,ro,inv)]; t1=[(a-o)*i for a,o,i in zip(bmax,ro,inv)]
    tn=[min(a,b) for a,b in zip(t0,t1)]; tx=[max(a,b) for a,b in zip(t0,t1)]
    tE=max(tn); tX=min(tx); axis=0 if tn[0]>=tn[1] and tn[0]>=tn[2] else (1 if tn[1]>=tn[2] else 2)
    if not tX>max(tE,0): return None
    tc=max(tE,tmin); tX=min(tX,tmax)
    if tc>=tX: return None
    cell_axis=axis
    if tmin>tE: axis=major_axis(rd); cell_axis=-1
    p=[o+d*tc for o,d in zip(ro,rd)]
    brick=clampi([c>>3 for c in cell_at(ro,rd,tc)],[0,0,0],[b-1 for b in bdims])
    tdB=[abs(8*i) for i in inv]; tmB=[((b+s)*8-o)*i for b,s,o,i in zip(brick,spos,ro,inv)]
    for _ in range(192):
        if tuple(brick) in bricks:
            base=[b*8 for b in brick]
            p=[o+d*tc for o,d in zip(ro,rd)]
            v=clampi(cell_at(ro,rd,tc),base,[b+7 for b in base])
            tmV=[(vv+s-o)*i for vv,s,o,i in zip(v,spos,ro,inv)]; tdV=[abs(i) for i in inv]
            tV=tc; vax=axis
            for _ in range(24):
                if tuple(v) in solid:
                    n=[0,0,0]; n[vax]=-step[vax]; return (tV,tuple(v),tuple(n))
                a=min_axis(tmV); tV=tmV[a]
                if tV>=tX: return None
                v[a]+=step[a]; tmV[a]+=tdV[a]; vax=a
                if any(x<b or x>b+7 for x,b in zip(v,base)): break
        ab=min_axis(tmB); tc=tmB[ab]
        if tc>=tX: return None
        brick[ab]+=step[ab]; tmB[ab]+=tdB[ab]; axis=ab; cell_axis=ab
        if any(b<0 or b>=d for b,d in zip(brick,bdims)): return None
    return None
def brute(solid, ro, rd, tmin):
    best=None
    for v in solid:
        tn=-1e30; tx=1e30; ax=-1; miss=False
        for k in range(3):
            lo=v[k]; hi=v[k]+1
            if abs(rd[k])<1e-12:
                if not (lo<=ro[k]<=hi): miss=True; break
                continue
            a=(lo-ro[k])/rd[k]; b=(hi-ro[k])/rd[k]
            if a>b: a,b=b,a
            if a>tn: tn=a; ax=k
            tx=min(tx,b)
        if miss or tn>tx or tx<tmin or tx-max(tn,tmin)<1e-7: continue
        t=max(tn,tmin)
        if best is None or t<best[0]-1e-9: best=(t,v,ax)
    return best
def run(n, seed):
    rng=random.Random(seed); st=dict(ok=0,miss_ok=0,tie=0,bad=0,normal_bad=0)
    for case in range(n):
        bdims=[rng.randint(1,3) for _ in range(3)]; dims=[b*8 for b in bdims]
        dens=rng.choice([0.002,0.02,0.1,0.4])
        solid=set((x,y,z) for x in range(dims[0]) for y in range(dims[1]) for z in range(dims[2]) if rng.random()<dens)
        if not solid: continue
        bricks=set((x//8,y//8,z//8) for x,y,z in solid)
        bmin=[min(v[k] for v in solid) for k in range(3)]; bmax=[max(v[k] for v in solid)+1 for k in range(3)]
        ro=[rng.uniform(0,d) for d in dims] if rng.random()<0.25 else [rng.uniform(-30,d+30) for d in dims]
        rd=[rng.uniform(0,d)-o for d,o in zip(dims,ro)]
        if DEGEN and rng.random()<0.15:
            k=rng.randrange(3); rd=[0,0,0]; rd[k]=rng.choice([-1,1])
        if DEGEN and rng.random()<0.1: ro=[float(round(x)) for x in ro]
        L=math.sqrt(sum(d*d for d in rd)); rd=[d/L for d in rd]
        h=trace(solid,bricks,bdims,ro,rd,bmin,bmax,0.0,1e9); b=brute(solid,ro,rd,0.0)
        if h is None and b is None: st['miss_ok']+=1; continue
        if h and b and abs(h[0]-b[0])<2e-3:
            if h[1]==b[1]:
                st['ok']+=1
                # нормаль: ось грани входа совпадает с эталонной (если старт не внутри вокселя)
                if b[2]>=0 and b[0]>1e-6 and h[2][b[2]]==0: st['normal_bad']+=1
            else: st['tie']+=1
            continue
        st['bad']+=1
        if st['bad']<=5: print("MISMATCH",case,"dda",h,"brute",b,"ro",ro,"rd",rd)
    return st
DEGEN=len(sys.argv)>3
print(run(int(sys.argv[1]), int(sys.argv[2])))
