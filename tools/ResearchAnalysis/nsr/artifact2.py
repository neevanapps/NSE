"""Nine-metric calibration artifact (schema nifty-market-state-calibration/2). The body is stored as a canonical JSON STRING and the hash covers that string's UTF-8 bytes, so Python and C# verify the
same bytes without re-serializing floats. The previous artifact (v1, eight metrics) is never modified; v2 records its identity and hash as parent."""
import hashlib, json
from . import composite as K

SCHEMA = 'nifty-market-state-calibration/2'
METHODOLOGY = K.METHODOLOGY_9
WINDOWS = (5, 10, 20)
BUCKETS = K.BUCKETS
TANH = 1.09861228866811
FUT_SIXTHS = {'f_price': 2, 'f_enriched': 2, 'f_ofi5': 1, 'f_md5': 1}
OPT_SIXTHS = {'o_greek': 2, 'o_enriched': 1, 'o_activity': 1, 'o_ofi5': 1, 'o_md5': 1}
COMPOSITE_TWELFTHS = {'f_price': 2, 'f_enriched': 2, 'f_ofi5': 1, 'f_md5': 1, 'o_greek': 2, 'o_enriched': 1, 'o_activity': 1, 'o_ofi5': 1, 'o_md5': 1}
POOLED = ('o_greek', 'o_md5')
UNITS = {'f_price': 'ratio %', 'f_enriched': 'ratio %', 'f_ofi5': 'ratio %', 'f_md5': 'price units (rupees) per event', 'o_greek': 'percentage points', 'o_enriched': 'ratio %', 'o_activity': 'ratio % of CE+PE rate',
         'o_ofi5': 'ratio %', 'o_md5': 'price units (rupees) per event'}
SCORE_INPUT = {'f_md5': 'raw', 'o_greek': 'raw', 'o_md5': 'raw'}   # everything else: num/den*100
SIGN = {'f_price': 'positive = futures price displacement up', 'f_enriched': 'positive = net aggressor buy volume (quote-derived, tick-rule fallback)',
        'f_ofi5': 'positive = net bid-side queue addition / ask-side removal (buy pressure), raw production sign',
        'f_md5': 'RAW production sign: positive = bid side holds more top-5 quantity; NOT the Dashboard display inversion',
        'o_greek': 'CE delta change - PE delta change (percentage points of start |delta|), production sign',
        'o_enriched': 'CE net aggressor buy - PE net aggressor buy over combined traded volume; positive = more net call buying than put buying (bullish underlying evidence); production sign, not inverted',
        'o_activity': 'CE traded-quantity rate - PE traded-quantity rate; carries NO aggressor direction; provisional',
        'o_ofi5': 'CE net OFI5 - PE net OFI5 over combined gross; positive = more CE buy pressure than PE',
        'o_md5': 'RAW production sign: CE mean MicroDev5 - PE mean MicroDev5 (price units); NOT inverted'}

def canonical(body): return json.dumps(body, sort_keys=True, separators=(',', ':'), ensure_ascii=True)
def sha_text(t): return hashlib.sha256(t.encode('utf-8')).hexdigest()

class ArtifactError(ValueError): pass

def validate(art, authorized=None, require_methodology=METHODOLOGY):
    if art.get('schema') != SCHEMA: raise ArtifactError('unsupported schema')
    bj = art.get('body_json')
    if not isinstance(bj, str): raise ArtifactError('missing body_json')
    if sha_text(bj) != art.get('body_sha256'): raise ArtifactError('body hash mismatch')
    b = json.loads(bj)
    m = b.get('methodology') or {}
    if m.get('id') != require_methodology: raise ArtifactError('scoring methodology mismatch')
    if m.get('metric_count') != 9: raise ArtifactError('metric count must be 9')
    ids = tuple(K.CORE9)
    if tuple(b['metrics'].keys()) != ids and set(b['metrics']) != set(ids): raise ArtifactError('metric identities differ from the approved nine')
    if COMPOSITE_TWELFTHS != b['weights']['composite_twelfths'] or FUT_SIXTHS != b['weights']['futures_sixths'] or OPT_SIXTHS != b['weights']['options_sixths']: raise ArtifactError('weights differ from the approved methodology')
    if sum(b['weights']['composite_twelfths'].values()) != 12: raise ArtifactError('weights do not sum to one')
    for k in ids:
        mm = b['metrics'][k]
        exp_in = SCORE_INPUT.get(k, 'ratio')
        if mm['score_input'] != exp_in or mm['raw_unit'] != UNITS[k] or mm['sign_convention'] != SIGN[k]: raise ArtifactError(f'{k}: input definition, unit or sign convention differs')
        if mm['calibration'] != ('pooled_dte' if k in POOLED else 'global'): raise ArtifactError(f'{k}: wrong calibration assignment')
    if b['calibration']['windows_bars'] != list(WINDOWS) or abs(b['tanh_constant'] - TANH) > 0: raise ArtifactError('calibration parameters differ')
    sess = b['sessions']
    if len(set(sess)) != len(sess): raise ArtifactError('duplicate sessions')
    if authorized is not None and any(s not in authorized for s in sess): raise ArtifactError('unauthorized calibration session')
    for k in ids:
        if set(b['references'].get(k, {})) != {str(n) for n in WINDOWS}: raise ArtifactError(f'{k}: missing window references')
        for n, r in b['references'][k].items():
            g = r['global_reference']
            if not (isinstance(g, (int, float)) and g > 0 and g < float('inf')): raise ArtifactError(f'{k}/{n}: invalid global reference')
            if not set(r['sessions']) <= set(sess): raise ArtifactError(f'{k}/{n}: sessions outside calibration set')
            if r['applied_calibration'] != b['metrics'][k]['calibration']: raise ArtifactError(f'{k}/{n}: applied calibration differs from metric assignment')
            for bk, e in r['dte'].items():
                if bk not in BUCKETS or not (e['pooled_reference'] > 0): raise ArtifactError(f'{k}/{n}/{bk}: invalid pooled reference')
                if e['reference'] is not None:
                    if not e['reference'] > 0: raise ArtifactError(f'{k}/{n}/{bk}: invalid bucket reference')
                    if abs(e['pooling_weight'] - e['session_count'] / r['session_count']) > 1e-12: raise ArtifactError(f'{k}/{n}/{bk}: pooling weight is not bucket sessions / all sessions')
                    if abs(e['pooled_reference'] - (e['pooling_weight'] * e['reference'] + (1 - e['pooling_weight']) * g)) > 1e-12 * max(1.0, g): raise ArtifactError(f'{k}/{n}/{bk}: pooled reference arithmetic')
    p = b.get('parent') or {}
    if not p.get('body_sha256') or not p.get('file_sha256') or not p.get('artifact_id'): raise ArtifactError('missing parent identity')
    return b

def reference_for(body, metric, window, dte_bucket):
    r = body['references'][metric][str(window)]
    if r['applied_calibration'] == 'global': return r['global_reference']
    if dte_bucket not in r['dte']: raise ArtifactError(f'unknown DTE bucket {dte_bucket}')
    return r['dte'][dte_bucket]['pooled_reference']
