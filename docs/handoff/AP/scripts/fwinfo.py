import sys, struct, math, os, collections
HW={1:'MP1',2:'MP2',3:'THM',4:'SMUIO',5:'FUSE',6:'CLKA',10:'PWR',11:'GC',12:'UVD/VCN',13:'AUDIO_AZ',14:'ACP',15:'DCI',271:'DMU',16:'DCO',272:'DIO',17:'XDMA',18:'DCEAZ',274:'DAZ',19:'SDPMUX',20:'NTB',24:'IOHC',28:'L2IMU',32:'VCE',34:'MMHUB',35:'ATHUB',36:'DBGU_NBIO',37:'DFX',38:'DBGU0',39:'DBGU1',40:'OSSSYS',41:'HDP',42:'SDMA0',43:'SDMA1',44:'ISP',45:'DBGU_IO',46:'DF',47:'CLKB',48:'FCH',49:'DFX_DAP',50:'L1IMU_PCIE',51:'L1IMU_NBIF',52:'L1IMU_IOAGR',66:'WAFLC',67:'FCH_USB_PD',70:'PCIE',80:'PCS',89:'DDCL',90:'SST',100:'IOAGR',108:'NBIF',124:'IOAPIC',128:'SYSTEMHUB',144:'NTBCCP',150:'UMC',168:'SATA',170:'USB',176:'CCXSEC',200:'XGMI',216:'XGBE',255:'MP0'}
def ent(b):
    if not b: return 0
    c=collections.Counter(b); n=len(b)
    return -sum(v/n*math.log2(v/n) for v in c.values())
def disc(p):
    d=open(p,'rb').read()
    sig,vmaj,vmin,ck,sz=struct.unpack_from('<IHHHH',d,0)
    off,_=struct.unpack_from('<HH',d,12)
    print(f'{os.path.basename(p)}: sig={sig:#x} v{vmaj}.{vmin} size={sz} ipdisc@{off}')
    s,ver,tsz,tid,nd=struct.unpack_from('<IHHIH',d,off)
    print(f'  ip table sig={s:#x} ver={ver} dies={nd}')
    for i in range(nd):
        did,doff=struct.unpack_from('<HH',d,off+14+4*i)
        _,nips=struct.unpack_from('<HH',d,doff); q=doff+4
        for _ in range(nips):
            hid,inst,nb,ma,mi,rev,hv=struct.unpack_from('<HBBBBBB',d,q); q+=8
            bases=struct.unpack_from('<%dI'%nb,d,q); q+=4*nb
            print(f'  {HW.get(hid,hid):10s} inst{inst} {ma}.{mi}.{rev} harv/var={hv:#x} bases='+' '.join(f'{b:#x}' for b in bases))
def common(p):
    d=open(p,'rb').read()
    if len(d)<32: return
    sz,hsz,hmaj,hmin,imaj,imin,uver,usz,uoff,crc=struct.unpack_from('<IIHHHHIIII',d,0)
    body=d[uoff:uoff+usz] if uoff<len(d) else b''
    print(f'{os.path.basename(p):26s} len={len(d):7d} hdr v{hmaj}.{hmin} ip {imaj}.{imin} ucode_ver={uver:#010x} usz={usz} uoff={uoff:#x} entropy={ent(body):.2f}')
for p in sys.argv[1:]:
    if p.endswith('ip_discovery.bin'): disc(p)
    else: common(p)
