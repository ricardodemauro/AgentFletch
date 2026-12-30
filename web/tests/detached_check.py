"""One background assignment with automatic worker wakes and no concurrent parent inputs."""
from functools import partial
import sys

import linked_check as linked
from linked_check import POSITIONS, REPORT

EDGE = 'detached'
PROMPT = 'Review release checks. Use detach_task for Analyst with zero history. '+linked.INSTRUCTIONS
FIRST = '9d9c9699ce9c37b652dacafc2a2a50f30f1d826b93d65784b438ddc91f376d28'
if linked.POLICY == linked.EXTENDED:
    FIRST = '0107947aa7233cfbaeaa2751250a865c5f59c2e0c98126c0aece39c2f6083085'
SCOPES = (FIRST, linked.SCOPES[1], 'a11b06962bf59c2e112eca4f9163c0d4f83f091185890ac88c0f924f40898be0',
          linked.READER, linked.READER, '05f8dc15f5e7b72697bbd6b753374626f1b89d6ebfb14a1d4de9f522d5ed5728')


class DetachedMeter(linked.LinkedMeter):
    scenario = 'detached-v1'


METER = DetachedMeter
proposal = partial(linked.proposal, tools=('detach_task', *linked.TOOLS[1:]))
admit = partial(linked.admit, scopes=SCOPES, prompt=PROMPT)
checkpoint = partial(linked.checkpoint, detached=True)
panel = partial(linked.panel, prompt=PROMPT,
                background=dict(wake=None,requested=False,question=True,completion=True,held=False))
corruptions = partial(linked.corruptions, detached=True, admission=admit)


if __name__ == '__main__':
    linked.main(sys.modules[__name__])
