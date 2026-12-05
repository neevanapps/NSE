"""Streaming read of a FROZEN raw tick file (read-only): futures receipt times and late-delivery statistics."""
import gzip, re
from .eligibility import receipt_gaps
_RX = re.compile(r'"id":(\d+),"tok":"(\d+)".*?"xts":"([^"]+)","rcv":"([^"]+)"')
def _sod(s): return int(s[11:13]) * 3600 + int(s[14:16]) * 60 + float(s[17:-1])
def scan_futures(path, future_token, lo, hi):
    needle = '"tok":"%s"' % future_token
    receipts, late = [], []
    with gzip.open(path, 'rt', encoding='utf-8') as f:
        for line in f:
            if needle not in line: continue
            m = _RX.search(line)
            if not m or m.group(2) != future_token: continue
            r = _sod(m.group(4)); x = _sod(m.group(3)); receipts.append(r)
            if r - x >= 10 and lo <= r <= hi: late.append(round(r - x, 3))
    return {'gaps': receipt_gaps(receipts, lo=lo, hi=hi), 'future_ticks': len(receipts), 'late_ge10s': len(late), 'late_max_s': max(late) if late else 0.0}
