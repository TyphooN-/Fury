"""Media-free probe for the port's synthetic actor profile; no network mode."""
from contextlib import ExitStack
from hashlib import sha256
import json
import os
from pathlib import Path
import re
import select
import subprocess
import sys
import time

H=Path(__file__).resolve().parent
PY='/usr/bin/python3'
FIXTURE_SHA='f8ef65970550fd88d4fe93f5ceb67e5e716bdcc8fdf5f5fe9e43fa9b69c898c2'
CAP=512
ROW_CAP=1024
DEMO_SECONDS=5.0
USAGE='only --demo or --client A|B supported; stdin for the latter is literal hex lines'


class Refused(ValueError):
    pass


def need(ok,why):
    if not ok:
        raise Refused(why)


class Bits:
    def __init__(self,data):
        need(type(data) is bytes and 2<=len(data)<=CAP and data[-1]!=0,'packet extent or stop bit')
        self.word=int.from_bytes(data,'little')
        self.end=self.word.bit_length()-1
        self.at=0
        need(self.end>=14,'packet extent or stop bit')

    def left(self):
        return self.end-self.at

    def read(self,n):
        need(0<=n<=self.left(),'truncated fixture bits')
        v=(self.word>>self.at)&((1<<n)-1)
        self.at+=n
        return v

    def ranged(self,n):
        value=0; mark=1
        while value+mark<n:
            if self.read(1):
                value+=mark
            mark<<=1
        return value

    def vector(self):
        exp=self.ranged(20)
        bias=1<<(exp+1)
        return [self.read(exp+2)-bias for unused in range(3)]


def decode(data):
    bits=Bits(data)
    pid=bits.read(14)
    if not bits.left():
        return {'kind':'keepalive','id':pid}
    need(bits.read(1)==0,'only one actor record is admitted')
    control=bits.read(1)
    op,cl=(bits.read(1),bits.read(1)) if control else (0,0)
    need(not control or op+cl==1,'ambiguous open or close flags')
    need(bits.read(1)==1,'fixture actor must be reliable')
    channel=bits.ranged(1023)
    seq=bits.read(10)
    need(bits.read(3)==2 and channel in (3,4,5),'out-of-profile actor channel')
    need(bits.read(12)==bits.left(),'packet contains a trailing record or short payload')
    result=dict(id=pid,channel=channel,seq=seq)
    if op:
        need(bits.read(1)==0,'expected a flat fixture net index')
        index=bits.read(31)
        need(index==(100 if channel==3 else 200),'wrong fixture net index')
        result.update(kind='local_open' if channel==3 else 'view_open',net_index=index)
        if channel!=3:
            result['position']=bits.vector()
    elif cl:
        need(channel!=3,'fixture cannot close the local actor')
        result['kind']='view_close'
    else:
        need(channel!=3 and bits.read(1)==1,'wrong property handle')
        result.update(kind='location',position=bits.vector())
    need(bits.left()==0,'payload tail')
    return result


class Probe:
    def __init__(self):
        self.last_packet=None
        self.local=False
        self.views={}
        self.retired=set()
        self.updates=0

    def receive(self,data):
        row=decode(data)
        pid=row['id']; kind=row['kind']
        need(self.last_packet is None or pid>self.last_packet,'packet order or replay')
        if kind=='local_open':
            need(not self.local,'second local open')
            need(row['seq']==1,'local reliable sequence')
            self.local=True
        else:
            need(self.local,'frame arrived before local actor')
            if kind!='keepalive':
                ch=row['channel']; seq=row['seq']
                if kind=='view_open':
                    need(ch not in self.views and ch not in self.retired,'reused view channel')
                    need(seq==1,'view open reliable sequence')
                    self.views[ch]=seq
                else:
                    need(ch in self.views,'not an active view')
                    need(seq==self.views[ch]+1,'view reliable sequence gap')
                    if kind=='view_close':
                        del self.views[ch]
                        self.retired.add(ch)
                    else:
                        self.views[ch]=seq
                        self.updates+=1
        self.last_packet=pid
        return row

    def summary(self):
        return dict(local_opens=int(self.local),updates=self.updates,active_views=sorted(self.views),
                    retired_views=sorted(self.retired),last_packet=self.last_packet)


def from_line(raw):
    need(type(raw) is bytes and 3<=len(raw)<=2*CAP+1 and
         re.fullmatch(rb'(?:[0-9a-f]{2})+\n',raw) is not None,'invalid or unbounded packet line')
    return bytes.fromhex(raw[:-1].decode('ascii'))


def on_worker_event(event,args):
    if event.startswith('socket.') or event in ('subprocess.Popen','os.system','os.fork','os.forkpty','os.exec','os.posix_spawn'):
        raise Refused('fixture worker refuses network and child dispatch')
    if event=='open' and (args[2] & (os.O_WRONLY|os.O_RDWR|os.O_CREAT|os.O_TRUNC|os.O_APPEND)):
        raise Refused('fixture worker refuses file writes')


def emit(value):
    print(json.dumps(value,sort_keys=True,separators=(',',':')),flush=True)


def client(who):
    sys.addaudithook(on_worker_event)
    probe=Probe()
    emit(dict(kind='ready',pid=os.getpid(),role=who))
    for frame in range(33):
        line=sys.stdin.buffer.readline(2*CAP+2)
        if not line:
            emit(dict(kind='end',pid=os.getpid(),summary=probe.summary()))
            return 0
        need(frame<32,'probe frame count')
        emit(probe.receive(from_line(line)))
    raise Refused('probe frame count')


class PeerProcess:
    def __init__(self,role,deadline):
        self.role=role; self.deadline=deadline; self.rest=b''; self.events=[]
        self.cmd=[PY,'-I','-B',str(H/'probe.py'),'--client',role]
        self.p=subprocess.Popen(self.cmd,cwd=H,env={'LC_ALL':'C'},stdin=subprocess.PIPE,stdout=subprocess.PIPE,
                                stderr=subprocess.PIPE,bufsize=0,close_fds=True)

    def remaining(self):
        left=self.deadline-time.monotonic()
        need(left>0,'owned client deadline')
        return left

    def line(self):
        while b'\n' not in self.rest:
            fd=self.p.stdout.fileno()
            ready,_,_=select.select([fd],[],[],self.remaining())
            need(ready,'owned client response deadline')
            more=os.read(fd,ROW_CAP+1-len(self.rest))
            need(more and len(self.rest)+len(more)<=ROW_CAP,'owned client stream ended or exceeded bound')
            self.rest+=more
        row,_,self.rest=self.rest.partition(b'\n')
        obj=json.loads(row)
        need(type(obj) is dict,'non-object client response')
        return obj

    def ready(self):
        need(self.line()==dict(kind='ready',pid=self.p.pid,role=self.role),'client producer identity')

    def send(self,raw):
        self.remaining()
        line=raw.hex().encode()+b'\n'
        need(self.p.stdin.write(line)==len(line),'short pipe write')
        obs=self.line()
        self.events.append(obs)
        return obs

    def finish(self):
        self.p.stdin.close()
        self.p.stdin=None
        end=self.line()
        rest,err=self.p.communicate(timeout=self.remaining())
        need(not self.rest and not rest and not err and self.p.returncode==0 and
             end.get('kind')=='end' and end.get('pid')==self.p.pid,'unsettled client termination')
        return dict(pid=self.p.pid,exit=self.p.returncode,argv=self.cmd,events=self.events,summary=end['summary'])

    def clean(self):
        if self.p.poll() is None:
            self.p.kill()
            self.p.wait(timeout=2)
        for stream in (self.p.stdin,self.p.stdout,self.p.stderr):
            if stream is not None:
                stream.close()


def run_demo():
    with (H/'fixture.json').open('rb') as f:
        raw=f.read(16385)
    need(sha256(raw).hexdigest()==FIXTURE_SHA,'fixture digest changed')
    fixture=json.loads(raw)
    need(fixture['schema']=='fury-client-probe-fixture/v1' and fixture['synthetic'] is True,'not the literal fixture')
    frames={name:from_line(s.encode('ascii')+b'\n') for name,s in fixture['frames'].items()}
    trace=[]; peers={}; deadline=time.monotonic()+DEMO_SECONDS

    with ExitStack() as owned:
        def start(label,role):
            c=PeerProcess(role,deadline)
            owned.callback(c.clean)
            c.ready()
            trace.append(dict(peer=label,action='start',pid=c.p.pid))
            return c

        def send(label,c,token,kind):
            raw=frames[token]
            result=c.send(raw)
            need(result.get('kind')==kind,'client event disagrees with fixture schedule')
            trace.append(dict(peer=label,action='frame',event=kind,fixture_key=token,raw_hex=raw.hex(),pid=c.p.pid))
            return result

        def stop(label,c):
            peers[label]=c.finish()
            trace.append(dict(peer=label,action='exit',pid=c.p.pid,exit=peers[label]['exit']))

        a=start('A','A')
        send('A',a,'pc','local_open')
        b=start('B1','B')
        send('B1',b,'pc','local_open')
        send('A',a,'original_view','view_open')
        send('B1',b,'original_view','view_open')
        before=send('A',a,'before','location')
        stop('B1',b)
        send('A',a,'closed','view_close')
        send('A',a,'gap','keepalive')
        b2=start('B2','B')
        send('B2',b2,'pc','local_open')
        retained=send('B2',b2,'b_new_view','view_open')
        send('A',a,'a_new_view','view_open')
        after=send('A',a,'after','location')
        stop('B2',b2)
        stop('A',a)
    need(len({p['pid'] for p in peers.values()})==3,'child identity reused during bounded fixture')
    need((before['channel'],before['position'],retained['position'],after['channel'],after['position'])==
         (4,[44,55,66],[71,72,73],5,[42,0,9]) and
         peers['A']['summary']==dict(local_opens=1,updates=2,active_views=[5],retired_views=[4],last_packet=11) and
         peers['B1']['events'][0]==peers['B2']['events'][0],'fixture behavior witness incomplete')
    return dict(schema='fury-stdio-actor-probe-observation/v1',producer='literal_synthetic_frames',
                transport='anonymous_stdio_pipes',events=trace,peers=peers,fixture_sha256=FIXTURE_SHA,
                rust_executed=False,media_opened=False,socket_opened=False,actual_host_generation_observed=False,
                actual_game_client_observed=False,private_udp_observed=False,retail_lan_observed=False)


def main(argv):
    try:
        if argv==['--demo']:
            emit(run_demo())
            return 0
        if len(argv)==2 and argv[0]=='--client' and argv[1] in ('A','B'):
            return client(argv[1])
        raise Refused(USAGE)
    except (OSError,ValueError,KeyError,TypeError,subprocess.TimeoutExpired) as e:
        print('probe refused: '+str(e),file=sys.stderr)
        return 2


if __name__=='__main__':
    raise SystemExit(main(sys.argv[1:]))
