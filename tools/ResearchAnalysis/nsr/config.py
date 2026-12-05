import os
BASE = os.environ.get('NSR_BASE', r'D:\Projects\Research-data\nifty_research_v1\dev')
DATASET = BASE + r'\dataset_v3'
MASK = BASE + r'\readiness_v3\mask_v2'
REGISTRY = BASE + r'\session_registry.json'
MANIFEST_DEV = BASE + r'\manifest_dev.json'
OUT = BASE + r'\research_phase1'
WINDOWS = (1, 3, 5, 10, 20)
CHART_WINDOWS = (5, 10, 20)
EVENT_DOMINATED = ('2026-09-29', '2026-09-30', '2026-10-01')
NAMES = {'f_price': 'Futures Price Dir', 'f_strict': 'Futures Strict Dir', 'f_enriched': 'Futures Enriched Dir', 'f_ofi_l1': 'Futures OFI (L1)', 'f_md_l1': 'Futures MicroDev (L1)',
         'f_ofi5': 'Futures OFI5', 'f_md5': 'Futures MicroDev5', 'f_depth': 'Futures Depth L5', 'o_strict': 'Options Strict Dir', 'o_enriched': 'Options Enriched Dir',
         'o_activity': 'Options Activity Dir', 'o_ofi_l1': 'Options OFI (L1) Dir', 'o_md_l1': 'Options MicroDev (L1) Dir', 'o_greek': 'Options Greek Delta Dir',
         'o_ofi5': 'Options OFI5 Dir', 'o_md5': 'Options MicroDev5 Dir', 'o_depth': 'Options Depth L5 Dir'}
OUT_R = BASE + r'\research_phase1_refinement'
OUT_N = BASE + r'\research_phase2_nine_metric'
