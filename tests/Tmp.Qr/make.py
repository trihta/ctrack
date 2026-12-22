import cv2,numpy as np,make_receipts as m,sys,os
rng=np.random.default_rng(11); os.makedirs(sys.argv[1])
P=[m.draw(r,i+1,r['photo'].get('ink',60)) for i,r in enumerate(m.RECEIPTS) if r.get('code',True)]
for n in range(60):
    p,d,_=P[n%6]; level=('normal','blurred','small')[n%3]
    share=float(rng.uniform(.4,.8)) if n%3<2 else float(rng.uniform(.25,.4))
    rng.choice([1,25]); sh=[None,'soft','hard'][rng.integers(3)]
    img=m.photograph(p,n,share,float(rng.uniform(-14,14)),str(rng.choice(['wood','grey','dark'])),float(rng.uniform(-.06,.06)),sh)
    if n%3: img=cv2.GaussianBlur(img,(0,0),float(rng.uniform(2,4.5) if n%3==1 else rng.uniform(1.5,3)))
    img=np.clip(img+rng.normal(0,8,img.shape),0,255).astype(np.uint8); img=cv2.imdecode(cv2.imencode('.jpg',img,[1,80])[1],1)
    cv2.imwrite(f'{sys.argv[1]}/{n:02d}-{level}.jpg',img,[1,95]); open(f'{sys.argv[1]}/{n:02d}-{level}.txt','w').write(d)
