"""Versioned calibration reference artifact for a future live shadow Market State. Fixed before a session starts; never updated automatically.
The references are exactly what composite.sequential_scores would use for a session that follows all calibration sessions."""
import hashlib, json, numpy as np
from . import composite as K

ARTIFACT_SCHEMA = 'nifty-market-state-calibration/1'
FORMULA = 'S = 100 * tanh(1.09861228866811 * x / ref), ref = session-weighted Q90 of |x| over the calibration sessions (global, or partially pooled by DTE bucket)'

class ArtifactError(ValueError): pass

def canonical(obj): return json.dumps(obj, sort_keys=True, separators=(',', ':'), ensure_ascii=True)

def body_hash(body): return hashlib.sha256(canonical(body).encode('ascii')).hexdigest()

def build_references(inputs, windows, metrics, applied):
    """inputs[(metric, window)] = DataFrame(date, dte_bucket, x) (the metric's strict sample, score convention). applied[metric] = 'global' | 'pooled_dte'."""
    out = {}
    for mk in metrics:
        out[mk] = {}
        for N in windows:
            d = inputs[(mk, N)]; sess = sorted(d.date.unique()); n = len(sess)
            g = K.reference_q90(d.x.to_numpy(), d.date.to_numpy())
            if g is None: raise ArtifactError(f'{mk} window {N}: no usable global reference')
            dte = {}
            for b in K.BUCKETS:
                sb = sorted(d[d.dte_bucket == b].date.unique())
                if not sb: dte[b] = {'sessions': [], 'session_count': 0, 'observations': 0, 'reference': None, 'pooling_weight': 0.0, 'pooled_reference': g, 'pooled_source': 'global_no_bucket_data'}; continue
                rb = K.reference_q90(d[d.dte_bucket == b].x.to_numpy(), d[d.dte_bucket == b].date.to_numpy())
                w = len(sb) / n if rb is not None else 0.0
                dte[b] = {'sessions': sb, 'session_count': len(sb), 'observations': int((d.dte_bucket == b).sum()), 'reference': rb, 'pooling_weight': w,
                          'pooled_reference': (w * rb + (1 - w) * g) if rb is not None else g, 'pooled_source': 'pooled' if rb is not None else 'global_bucket_below_safeguard'}
            out[mk][str(N)] = {'applied_calibration': applied[mk], 'global_reference': g, 'observations': int(len(d)), 'session_count': n, 'sessions': sess, 'dte': dte}
    return out

def validate(artifact, authorized_sessions=None):
    """Fail closed. Returns None or raises ArtifactError."""
    if artifact.get('schema') != ARTIFACT_SCHEMA: raise ArtifactError('incompatible artifact schema')
    body = artifact.get('body')
    if not isinstance(body, dict): raise ArtifactError('missing body')
    if body_hash(body) != artifact.get('body_sha256'): raise ArtifactError('body hash mismatch')
    for k in ('metrics', 'dataset', 'eligibility_mask', 'calibration', 'sessions'):
        if k not in body: raise ArtifactError(f'missing section {k}')
    if authorized_sessions is not None:
        bad = [s for s in body['sessions'] if s not in authorized_sessions]
        if bad: raise ArtifactError(f'unauthorized calibration sessions {bad}')
    if len(set(body['sessions'])) != len(body['sessions']): raise ArtifactError('duplicate sessions')
    for mk, wins in body['references'].items():
        for N, r in wins.items():
            if not (isinstance(r['global_reference'], (int, float)) and np.isfinite(r['global_reference']) and r['global_reference'] > 0): raise ArtifactError(f'{mk}/{N}: invalid global reference')
            if r['applied_calibration'] not in ('global', 'pooled_dte'): raise ArtifactError(f'{mk}/{N}: unknown calibration')
            if not set(r['sessions']) <= set(body['sessions']): raise ArtifactError(f'{mk}/{N}: sessions outside the calibration set')
            for b, e in r['dte'].items():
                if e['pooled_reference'] is None or not e['pooled_reference'] > 0: raise ArtifactError(f'{mk}/{N}/{b}: invalid pooled reference')
                if e['reference'] is not None and abs(e['pooling_weight'] - e['session_count'] / r['session_count']) > 1e-12: raise ArtifactError(f'{mk}/{N}/{b}: pooling weight is not bucket sessions / all sessions')
    return None

def reference_for(artifact, metric, window, dte_bucket):
    """The reference a live scorer must use for one metric, window and the session's DTE bucket. Unknown identity raises: no silent default."""
    try: r = artifact['body']['references'][metric][str(window)]
    except KeyError: raise ArtifactError(f'no reference for {metric}/{window}')
    if r['applied_calibration'] == 'global': return r['global_reference']
    if dte_bucket not in r['dte']: raise ArtifactError(f'unknown DTE bucket {dte_bucket}')
    return r['dte'][dte_bucket]['pooled_reference']
