"""Read-only pass over the FROZEN raw tick files of dataset v3 (no database, no network).
Per session it measures, from ReceivedAt/ExchangeTimestamp only:
  * futures receipt gaps > 5 s inside 09:15-15:30 IST (eligibility rule 1 of forward-prep/04-datasets-and-eligibility.md)
  * the largest receipt gap over all subscribed tokens
  * futures ticks received >= 10 s after their exchange timestamp
  * per completed bar: the latest availability (max(ReceivedAt, ExchangeTimestamp)) over EVERY frozen tick fed into that bar,
    to compare with the bar's nominal available_ist (the closing futures tick).
Usage: python scan_raw_ticks.py <dataset_v3 root> <out json folder> [date ...]
"""
import sys, re, gzip, json, csv, os
root, out = sys.argv[1], sys.argv[2]
dates = sys.argv[3:]
man = json.load(open(os.path.join(root, 'manifest.json'), encoding='utf-8'))
fut = {d['date']: d['futureToken'] for d in man['days']}
if not dates: dates = [d['date'] for d in man['days']]
rx = re.compile(r'"id":(\d+),"tok":"(\d+)".*?"xts":"([^"]+)","rcv":"([^"]+)"')
def sod(s): return int(s[11:13]) * 3600 + int(s[14:16]) * 60 + float(s[17:-1])
for d in dates:
    bars = list(csv.DictReader(open(f'{root}/days/{d}/nifty_{d}_bars_wide.csv', encoding='utf-8')))
    last_ids = [int(b['last_source_tick_id']) for b in bars]
    nb = len(bars); maxav = [0.0] * nb; maxav_tok = [''] * nb; skew = [0] * nb
    ftok = fut[d]; i = 0
    prev_f = None; prev_a = None; fgaps = []; amax = (0.0, 0, 0)
    late = 0; latemax = 0.0; late_list = []; nfut = 0; ntot = 0
    lo, hi = 13500.0, 36000.0  # 09:15 and 15:30 IST as seconds of the UTC day
    with gzip.open(f'{root}/raw/{d}/ticks.jsonl.gz', 'rt', encoding='utf-8') as f:
        for line in f:
            m = rx.search(line)
            if not m: continue
            tid = int(m.group(1)); tok = m.group(2); x = sod(m.group(3)); r = sod(m.group(4)); ntot += 1
            av = r if r >= x else x
            while i < nb and tid > last_ids[i]: i += 1
            if i < nb:
                if av > maxav[i]: maxav[i] = av; maxav_tok[i] = tok
                if x > r: skew[i] += 1
            if prev_a is not None and r - prev_a > amax[0] and lo <= prev_a and r <= hi: amax = (r - prev_a, prev_a, r)
            prev_a = r
            if tok == ftok:
                nfut += 1
                lag = r - x
                if lag >= 10 and lo <= r <= hi:
                    late += 1; late_list.append((tid, round(lag, 3)))
                    if lag > latemax: latemax = lag
                if prev_f is not None and r - prev_f > 5.0 and r >= lo and prev_f <= hi:
                    fgaps.append({'start_s': prev_f, 'end_s': r, 'gap_s': round(r - prev_f, 3), 'last_tick_id_before': ptid, 'first_tick_id_after': tid})
                prev_f = r; ptid = tid
    res = {'date': d, 'future_token': ftok, 'ticks': ntot, 'future_ticks': nfut, 'futures_gaps_gt5s': fgaps,
           'max_all_token_gap_s': round(amax[0], 3), 'all_token_gap_from_s': amax[1], 'all_token_gap_to_s': amax[2],
           'future_late_ge10s': late, 'future_late_max_s': round(latemax, 3),
           'bar_max_available_s': maxav, 'bar_max_available_token': maxav_tok, 'bar_ticks_with_exchange_after_receipt': skew}
    json.dump(res, open(f'{out}/scan_{d}.json', 'w'))
    print(d, 'ticks', ntot, 'fut gaps>5s', len(fgaps), 'max all-token gap', res['max_all_token_gap_s'], 'late>=10s', late, 'max', res['future_late_max_s'], flush=True)
