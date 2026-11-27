"""End-to-end tests using generated, non-user ISO/MDF images. Python 3 stdlib only."""
import hashlib
import json
import pathlib
import struct
import subprocess
import tempfile

APP = pathlib.Path(__file__).resolve().parents[1]
EXE = APP / 'MDFExtractor.exe'
SECTOR = 2048
PAYLOAD = bytes(range(256)) * 40 + b'END-OF-FILE'
JAPANESE = 'MDFの展開テストです。\r\n'.encode('utf-8')

def both16(n): return struct.pack('<H', n) + struct.pack('>H', n)
def both32(n): return struct.pack('<I', n) + struct.pack('>I', n)

def record(name, extent, size, directory=False):
    length = 33 + len(name) + (1 if len(name) % 2 == 0 else 0)
    result = bytearray(length)
    result[0] = length
    result[2:10] = both32(extent)
    result[10:18] = both32(size)
    result[18:25] = bytes([126, 11, 6, 12, 0, 0, 36])
    result[25] = 2 if directory else 0
    result[28:32] = both16(1)
    result[32] = len(name)
    result[33:33 + len(name)] = name
    return result

def make_iso():
    image = bytearray(96 * SECTOR)
    for block, joliet in [(16, False), (17, True)]:
        p = bytearray(SECTOR)
        p[0:7] = bytes([2 if joliet else 1]) + b'CD001\x01'
        p[8:40] = b' ' * 32
        p[40:72] = b'MDF_TEST'.ljust(32, b' ')
        p[80:88] = both32(96)
        p[120:124] = both16(1)
        p[124:128] = both16(1)
        p[128:132] = both16(SECTOR)
        root, child = (25, 26) if joliet else (23, 24)
        name = '資料'.encode('utf-16-be') if joliet else b'DOCS'
        table_size = 10 + 8 + len(name) + len(name) % 2
        p[132:140] = both32(table_size)
        le, be = (21, 22) if joliet else (19, 20)
        p[140:144] = struct.pack('<I', le)
        p[148:152] = struct.pack('>I', be)
        p[156:190] = record(b'\0', root, SECTOR, True)
        p[881] = 1
        if joliet: p[88:91] = b'%/E'
        image[block*SECTOR:(block+1)*SECTOR] = p
        for table_sector, endian in [(le, '<'), (be, '>')]:
            table = b'\x01\0' + struct.pack(endian+'I', root) + struct.pack(endian+'H', 1) + b'\0\0'
            table += bytes([len(name), 0]) + struct.pack(endian+'I', child) + struct.pack(endian+'H', 1) + name + b'\0'*(len(name)%2)
            image[table_sector*SECTOR:table_sector*SECTOR+len(table)] = table
        data_name = 'data.bin'.encode('utf-16-be') if joliet else b'DATA.BIN;1'
        empty_name = 'empty.txt'.encode('utf-16-be') if joliet else b'EMPTY.TXT;1'
        text_name = '説明.txt'.encode('utf-16-be') if joliet else b'README.TXT;1'
        directory = record(b'\0', root, SECTOR, True)+record(b'\1', root, SECTOR, True)+record(name, child, SECTOR, True)+record(data_name, 30, len(PAYLOAD))+record(empty_name, 39, 0)
        sub = record(b'\0', child, SECTOR, True)+record(b'\1', root, SECTOR, True)+record(text_name, 38, len(JAPANESE))
        image[root*SECTOR:root*SECTOR+len(directory)] = directory
        image[child*SECTOR:child*SECTOR+len(sub)] = sub
    image[18*SECTOR:18*SECTOR+7] = b'\xffCD001\x01'
    image[30*SECTOR:30*SECTOR+len(PAYLOAD)] = PAYLOAD
    image[38*SECTOR:38*SECTOR+len(JAPANESE)] = JAPANESE
    return bytes(image)

def make_raw(iso, stride, offset, pregap=0):
    blocks = []
    for i in range(len(iso)//SECTOR):
        b = bytearray(stride)
        if stride in (2352, 2448):
            b[:12] = b'\0'+b'\xff'*10+b'\0'
            b[15] = 1 if offset == 16 else 2
        b[offset:offset+SECTOR] = iso[i*SECTOR:(i+1)*SECTOR]
        blocks.append(b)
    return b'\0'*(pregap*stride)+b''.join(blocks)

def make_mds(stride, sectors, start=0, sessions=1, files=1, audio=False):
    b = bytearray(300)
    b[:16] = b'MEDIA DESCRIPTOR'
    b[16:18] = b'\x01\x05'
    struct.pack_into('<H', b, 20, sessions)
    struct.pack_into('<I', b, 80, 88)
    b[98] = 2 if audio else 1
    struct.pack_into('<I', b, 108, 112)
    b[112] = 0xAA
    b[116] = 1
    struct.pack_into('<I', b, 124, 280)
    struct.pack_into('<H', b, 128, stride)
    struct.pack_into('<Q', b, 152, start)
    struct.pack_into('<I', b, 160, files)
    struct.pack_into('<II', b, 280, 150, sectors)
    if audio:
        b[192] = 0xA9
        b[196] = 2
    return b

def cli(source, destination, mode='extract', success=True):
    log = destination / (source.stem+'_'+mode+'.log')
    p = subprocess.run([str(EXE), '--cli', mode, str(source), str(destination), str(log)], timeout=45)
    detail = log.read_text('utf-8')
    assert (p.returncode == 0) == success, detail
    if not success:
        assert 'ERROR=' in detail
        assert not list(destination.glob('.mdf-work-*'))
        return detail
    result = pathlib.Path(next(line[7:] for line in detail.splitlines() if line.startswith('RESULT=')))
    if mode == 'extract':
        assert (result / 'data.bin').read_bytes() == PAYLOAD
        assert (result / '資料' / '説明.txt').read_bytes() == JAPANESE
        assert (result / 'empty.txt').read_bytes() == b''
        assert len([f for f in result.rglob('*') if f.is_file()]) == 3
    assert not list(destination.glob('.mdf-work-*'))
    return result

def run(root):
    root.mkdir(parents=True, exist_ok=True)
    destination = root / 'out'; destination.mkdir(exist_ok=True)
    iso = make_iso(); results = []
    for stride, offset in [(2048,0),(2352,16),(2352,24),(2448,16),(2448,24),(2336,8),(2144,0)]:
        path = root / ('日本語 image_%s_%s.mdf'%(stride,offset))
        path.write_bytes(make_raw(iso,stride,offset))
        digest = hashlib.sha256(path.read_bytes()).hexdigest()
        cli(path,destination)
        converted = cli(path,destination,'iso')
        assert converted.read_bytes() == iso
        assert hashlib.sha256(path.read_bytes()).hexdigest() == digest
        results.append('extract + byte-exact ISO: %s/%s'%(stride,offset))
    path = root/'pregap.mdf';path.write_bytes(make_raw(iso,2352,16,150))
    cli(path,destination);results.append('150-sector pregap detection')
    path = root/'with_mds.mdf';path.write_bytes(make_raw(iso,2448,16))
    path.with_suffix('.mds').write_bytes(make_mds(2448,96))
    cli(path.with_suffix('.mds'),destination);results.append('MDS companion selection')
    path = root/'mixed.mdf';path.write_bytes(make_raw(iso,2352,16)+b'\0'*(2352*40))
    path.with_suffix('.mds').write_bytes(make_mds(2352,96,audio=True))
    cli(path,destination);results.append('first data track with trailing audio')
    for name,data in [('unknown',b'\0'*65536),('truncated',make_raw(iso,2352,16)[:-2352*20])]:
        path=root/(name+'.mdf');path.write_bytes(data);cli(path,destination,success=False);results.append('reject '+name)
    path=root/'bad_mode.mdf';b=bytearray(make_raw(iso,2352,16));b[30*2352+15]=2;path.write_bytes(b)
    cli(path,destination,success=False);results.append('reject mixed sector mode')
    for name,extra in [('multi_session',{'sessions':2}),('split',{'files':2})]:
        path=root/(name+'.mdf');path.write_bytes(make_raw(iso,2352,16));path.with_suffix('.mds').write_bytes(make_mds(2352,96,**extra))
        cli(path,destination,success=False);results.append('reject '+name)
    path=root/'repeat.iso';path.write_bytes(iso)
    a=cli(path,destination);(a/'KEEP.txt').write_text('untouched')
    b=cli(path,destination);assert a!=b and (a/'KEEP.txt').read_text()=='untouched';results.append('repeat extraction without overwrite')
    return results

if __name__ == '__main__':
    import sys
    if len(sys.argv)>1:
        results=run(pathlib.Path(sys.argv[1]).resolve())
    else:
        with tempfile.TemporaryDirectory(prefix='mdf-tests-') as tmp: results=run(pathlib.Path(tmp))
    print(json.dumps({'passed':len(results),'checks':results},ensure_ascii=False,indent=2))
