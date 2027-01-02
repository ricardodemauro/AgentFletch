"""One background assignment with automatic worker wakes and no concurrent parent inputs."""
from functools import partial
import sys

import linked_check as linked
from linked_check import POSITIONS

EDGE = 'detached'
PROMPT = 'Review release checks. Use detach_task for Analyst with zero history. '+linked.INSTRUCTIONS
FIRST = 'e2ce7d49b09db5cde232471e69b6a4434efde81ddc8940cf1ef7dfbfe2749562'
if linked.POLICY == linked.EXTENDED:
    FIRST = '28c3a26a3280c9d8d968a3581971580e86bec167d24e5608d58ffb1dbd0432d8'
SCOPES = (FIRST, linked.SCOPES[1], 'cbccfc6e06f87d32177aee2a98522d73657084d54c84e4ece6504476719100e4',
          linked.READER, linked.READER, '29bc87ffe882eb603feedf676203acbfa2eb38d941ed6839de3b2c8510533d0f')


class DetachedMeter(linked.LinkedMeter):
    scenario = 'detached-v2'


METER = DetachedMeter
proposal = partial(linked.proposal, tools=('detach_task', *linked.TOOLS[1:]))
admit = partial(linked.admit, scopes=SCOPES, prompt=PROMPT)
checkpoint = partial(linked.checkpoint, detached=True)
panel = partial(linked.panel, prompt=PROMPT,
                background=dict(wake=None,requested=False,question=True,completion=True,held=False))
corruptions = partial(linked.corruptions, detached=True, admission=admit)


if __name__ == '__main__':
    linked.main(sys.modules[__name__])
