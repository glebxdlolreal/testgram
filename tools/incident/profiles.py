import bson, json, gzip, struct, hashlib
from pathlib import Path
root=Path("artifacts/incident-20261218")
import os, re, collections
os.umask(0o077)
out=root/'profiles-offline'
out.mkdir(mode=0o700,exist_ok=True)
profiles=json.loads((root/'replay-7/profiles.json').read_bytes())
archive = Path('/var/backups/testgram/incident-20261218T173605Z/quiesced-20261218T213737Z.gz')
def check(ok):
    if not ok:
        raise ValueError("Inconsistent offline evidence")
check(hashlib.sha256(archive.read_bytes()).hexdigest() == 'b0521bc1929954e940a3d04f398b3c7ebee58b243815fd9c919d9753af783925')
check(hashlib.sha256((root/'replay-7/profiles.json').read_bytes()).hexdigest() == '9b0755664c23aad4732fd48455a1fd5fe5071525757617e481bb39ec9a499026')
users = {}
with (root/'gallery-7/backup/profiletest/eventflow.events.bson').open('rb') as src:
    events = {e['_id']: e for e in bson.decode_file_iter(src)}
for row in profiles:
    deletion = row['deletion']
    e = events[deletion]
    uid = json.loads(e['Data'])['UserId']
    check(uid not in users and json.loads(e['Metadata'])['event_name']=='UserDeletedEvent')
    users[uid] = dict(_id=e['AggregateId'], UserId=bson.Int64(uid), Deletion=deletion,
                      Historical=row['profile'], IsDeleted=True)
check(len(users)==len({r['_id'] for r in users.values()})==7)

def block(f):
    while True:
        head = f.read(4)
        n = int.from_bytes(head, 'little', signed=True)
        if n == -1:
            return
        check(5 <= n <= 64000000)
        raw = head + f.read(n-4)
        check(len(raw)==n)
        yield raw

counts = collections.Counter()
skip = re.compile('auth|token|password|session|device|passkey|code|secret|snapshot|rpcresult', re.I)
def documents():
    with gzip.open(archive, 'rb') as f:
        check(f.read(4) == bytes.fromhex('6de29981'))
        header = block(f)
        next(header)
        expected = {m['collection'] for m in map(bson.decode,header) if m['db']=='tg'}
        finished = set()
        while f.peek(1):
            records = block(f)
            ns = bson.decode(next(records))
            name = ns['collection']
            if ns['db']!='tg':
                for _ in records:
                    pass
                continue
            check(name in expected and name not in finished)
            if ns['EOF']:
                finished.add(name)
            counts[name] += 0
            excluded = skip.search(name)
            for raw in records:
                counts[name] += 1
                if not excluded:
                    yield name, raw
        check(finished == expected)

fields = {u:collections.Counter() for u in users}
links = {u:collections.Counter() for u in users}
keys = {str(u):u for u in users}
keys.update({r['_id']:u for u,r in users.items()})
patterns = [key.encode() for key in keys] + [struct.pack('<i',u) for u in users] + [struct.pack('<d',u) for u in users]
def refs(value,path,found):
    if isinstance(value,dict):
        for k,v in value.items():
            refs(v,path+'.'+k,found)
    elif isinstance(value,list):
        for v in value:
            refs(v,path,found)
    elif isinstance(value,(int,float)) and value in users:
        found.add((int(value),path))
    elif isinstance(value,str) and value in keys:
        found.add((keys[value],path))

models = collections.Counter()
anchors, peers, channels, messages, photos = set(), set(), set(), set(), set()
checks = []
for name,raw in documents():
    if name == 'eventflow-channelreadmodel':
        channels.add(bson.decode(raw)['ChannelId'])
    if name == 'eventflow-userreadmodel':
        peers.add(bson.decode(raw)['UserId'])
    if name == 'eventflow-messagereadmodel':
        msg = bson.decode(raw)
        messages.add((msg['OwnerPeerId'],msg['MessageId']))
    if not any(p in raw for p in patterns):
        continue
    doc = bson.decode(raw)
    if name == 'eventflow.events':
        if doc['_id'] in {r['Deletion'] for r in users.values()}:
            uid = json.loads(doc['Data'])['UserId']
            check(users[uid]['Deletion']==doc['_id'] and users[uid]['_id']==doc['AggregateId'])
            anchors.add(uid)
        doc = dict(Data=json.loads(doc['Data']),AggregateId=doc['AggregateId'])
    found = set()
    refs(doc,'',found)
    for uid in {u for u,k in found}:
        links[uid][name] += 1
    for uid,k in found:
        fields[uid][name+k] += 1
    if name=='eventflow-userreadmodel' and doc['UserId'] in users:
        uid=doc['UserId']
        check(doc['_id']==users[uid]['_id'] and doc['IsDeleted'] is True)
        models[uid]+=1
    elif name=='eventflow-dialogreadmodel' and doc['OwnerId'] in users and not doc.get('IsDeleted'):
        checks.append((doc['OwnerId'],'top',doc.get('TopMessage'),doc['ToPeerId']))
    elif name=='eventflow-channelmemberreadmodel' and doc['UserId'] in users:
        checks.append((doc['UserId'],'channel',doc['ChannelId'],None))
    elif name=='eventflow-contactreadmodel':
        for a,b in [('SelfUserId','TargetUserId'),('TargetUserId','SelfUserId')]:
            if doc[a] in users:
                checks.append((doc[a],'contact',doc[b],None))
    elif name=='eventflow-photoreadmodel':
        photos.add((doc.get('UserId'),doc.get('PhotoId')))
check(models==collections.Counter(users.keys()) and anchors==set(users))
warnings = {u:collections.Counter() for u in users}
for uid,kind,target,peer in checks:
    if kind=='channel' and target not in channels:
        warnings[uid]['channelMissing']+=1
    if kind=='contact' and target not in peers:
        warnings[uid]['contactMissing']+=1
    if kind=='top' and target and (uid,target) not in messages and not (peer in channels and (peer,target) in messages):
        warnings[uid]['topMissing']+=1
for uid,user in users.items():
    photo=user['Historical'].get('ProfilePhotoId')
    if photo and (uid,photo) not in photos:
        warnings[uid]['photoMissing']+=1
report=dict(collections=counts, excluded=sorted(n for n in counts if skip.search(n)),
            links=links, fields=fields, warnings=warnings)
(out/'audit.json').write_text(json.dumps(report,indent=2))
(out/'profiles.bson').write_bytes(b''.join(bson.encode(user) for user in users.values()))
print(len(users), len(counts),len(report['excluded']),sum(counts.values()),warnings)
