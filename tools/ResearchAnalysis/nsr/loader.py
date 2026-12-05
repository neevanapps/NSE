"""The ONLY sanctioned way for research scripts to read dataset v3 rolling windows. It fails closed (raises DatasetRefusal) when anything is unverified, and it never
falls back to the dataset's own `window_eligible` flag: eligibility comes exclusively from the separately versioned mask."""
from __future__ import annotations
import hashlib, json, os
import numpy as np, pandas as pd
from . import eligibility as E

class DatasetRefusal(Exception):
    pass

KEYS = ['date', 'bar_seq', 'window_bars']
REQUIRED_MASK_COLS = KEYS + ['integrity_eligible', 'lump_free', 'cc8_strict', 'cc8_broad', 'dte_calendar_days', 'universe_contracts'] + ['sup_' + m for m in E.METRICS]

def _sha(path):
    h = hashlib.sha256()
    with open(path, 'rb') as f:
        for b in iter(lambda: f.read(1 << 20), b''): h.update(b)
    return h.hexdigest()

def _authorized(registry_path, manifest_dev_path):
    for p in (registry_path, manifest_dev_path):
        if not os.path.isfile(p): raise DatasetRefusal(f'authorization source missing: {p}')
    man = json.load(open(manifest_dev_path, encoding='utf-8')); reg = json.load(open(registry_path, encoding='utf-8'))
    ok = set(man.get('partitions', {}).get('development', []))
    for s in reg.get('sessions', []):
        if s.get('authorization') == 'authorized' and s.get('partition') == 'development': ok.add(s['date'])
    return ok

class ResearchDataset:
    def __init__(self, df, provenance, sessions):
        self.df, self.provenance, self.sessions = df, provenance, sessions

    ALIASES = {'o_md5_tob': 'o_md5'}   # research variant: the dimensionless TOB5 form of Options MicroDev5 Dir (num/den*100 = (mean TOB5 CE - mean TOB5 PE)/2*100), same constituents and support as o_md5

    def score_input(self, metric, convention='display'):
        """Metric value in score convention. 'display' (default, Phase 1) = production Dashboard display convention for standalone MicroDev (inverted once); 'raw' = stored production sign (Phase 1 refinement baseline). Missing stays NaN."""
        base = self.ALIASES.get(metric, metric); col = E.METRICS[base][0]; d = self.df
        if metric in E.RAW_ONLY: v = d[col + '_raw']
        else:
            den = d[col + '_den']; v = (d[col + '_num'] / den * 100.0).where(den > 0)
        if metric == 'o_md5_tob': return v   # direction ratio is already dimensionless; never inverted
        return -v if convention == 'display' and metric in E.DISPLAY_INVERTED else v

    def sample(self, metric, strict=True, convention='display'):
        """Boolean row mask: integrity-eligible (research rules), lump-free when strict, constituents fully supported, value present. Missing stays missing."""
        base = self.ALIASES.get(metric, metric)
        d = self.df; m = (d.integrity_eligible == 1) & (d['sup_' + base] == 1) & self.score_input(metric, convention).notna()
        return m & (d.lump_free == 1) if strict else m

    def aligned(self, metrics, strict=True):
        m = pd.Series(True, index=self.df.index)
        for k in metrics: m &= self.sample(k, strict)
        return m

    def stamp(self):
        p = self.provenance
        return {'mask_sha256': p['mask']['sha256'], 'dataset_manifest_sha256': p['dataset']['manifest_sha256'], 'dataset_commit': p['dataset']['git_commit'], 'rule_version': p['rule_version'], 'sessions': self.sessions}

def load_research_dataset(dataset_root, mask_dir, registry_path, manifest_dev_path, sessions=None, verify_file_hashes=True):
    prov_path, mask_path = os.path.join(mask_dir, 'eligibility_provenance_v2.json'), os.path.join(mask_dir, 'eligibility_mask_v2.csv')
    if not os.path.isfile(mask_path) or not os.path.isfile(prov_path): raise DatasetRefusal('eligibility mask or its provenance is missing; refusing to fall back to window_eligible')
    prov = json.load(open(prov_path, encoding='utf-8'))
    if prov.get('schema') != E.MASK_SCHEMA or prov.get('rule_version') != E.RULE_VERSION: raise DatasetRefusal(f"incompatible mask version {prov.get('schema')}/{prov.get('rule_version')}")
    if _sha(mask_path) != prov['mask']['sha256']: raise DatasetRefusal('mask file hash does not match its provenance')
    man_path = os.path.join(dataset_root, 'manifest.json')
    if not os.path.isfile(man_path): raise DatasetRefusal('dataset manifest missing')
    man = json.load(open(man_path, encoding='utf-8'))
    pd_ = prov['dataset']
    if _sha(man_path) != pd_['manifest_sha256'] or man['code']['gitCommit'] != pd_['git_commit'] or man['exportedAtUtc'] != pd_['exported_at_utc']:
        raise DatasetRefusal('recorded dataset identity does not match the dataset on disk')
    auth = _authorized(registry_path, manifest_dev_path)
    wanted = list(sessions) if sessions else list(pd_['dates'])
    for s in wanted:
        if s not in auth: raise DatasetRefusal(f'unauthorized session {s}')
        if s not in pd_['dates']: raise DatasetRefusal(f'session {s} is not covered by the mask')
    mask = pd.read_csv(mask_path)
    miss = [c for c in REQUIRED_MASK_COLS if c not in mask.columns]
    if miss: raise DatasetRefusal(f'mask is missing columns {miss}')
    if mask[KEYS].isna().any().any(): raise DatasetRefusal('mask has empty key values')
    if mask.duplicated(KEYS).any(): raise DatasetRefusal('mask has duplicated (date, bar_seq, window_bars) keys')
    frames = []
    for s in wanted:
        if verify_file_hashes:
            for n, h in prov['days'][s]['files_sha256'].items():
                fp = f'{dataset_root}/days/{s}/nifty_{s}_{n}.csv'
                if not os.path.isfile(fp) or _sha(fp) != h: raise DatasetRefusal(f'{s} {n} does not match the recorded hash')
        r = pd.read_csv(f'{dataset_root}/days/{s}/nifty_{s}_rolling_windows_v3.csv', dtype={'bar_seq': int, 'window_bars': int})
        if r.duplicated(['bar_seq', 'window_bars']).any(): raise DatasetRefusal(f'{s}: duplicated rolling keys')
        r['date'] = s
        m = mask[mask.date == s].rename(columns={'dte_calendar_days': 'dte_days_mask'})
        a, b = set(zip(r.bar_seq, r.window_bars)), set(zip(m.bar_seq, m.window_bars))
        if a != b: raise DatasetRefusal(f'{s}: {len(a ^ b)} rolling/mask keys are unmatched')
        frames.append(r.merge(m, on=KEYS, suffixes=('', '_mask'), validate='one_to_one'))
    df = pd.concat(frames, ignore_index=True)
    for c in df.columns:
        if c.endswith(('_raw', '_num', '_den')): df[c] = pd.to_numeric(df[c], errors='coerce')
    df['dte_bucket'] = np.where(df.dte_days_mask >= 2, 'DTE2+', np.where(df.dte_days_mask == 1, 'DTE1', np.where(df.dte_days_mask == 0, 'DTE0', 'unknown')))
    return ResearchDataset(df, prov, wanted)
