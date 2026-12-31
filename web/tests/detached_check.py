"""One background assignment with automatic worker wakes and no concurrent parent inputs."""
from functools import partial
import sys

import linked_check as linked
from linked_check import POSITIONS

EDGE = 'detached'
PROMPT = 'Review release checks. Use detach_task for Analyst with zero history. '+linked.INSTRUCTIONS
FIRST = '9de91f90510864567b30df251f37cba6726be9075a7f4eac99c7b2a54a56da89'
if linked.POLICY == linked.EXTENDED:
    FIRST = '083b7653eea5e99166238ef10396b2bd80faea8a72d78cf1ec22195e5c1cb2af'
SCOPES = (FIRST, linked.SCOPES[1], 'a11b06962bf59c2e112eca4f9163c0d4f83f091185890ac88c0f924f40898be0',
          linked.READER, linked.READER, '05f8dc15f5e7b72697bbd6b753374626f1b89d6ebfb14a1d4de9f522d5ed5728')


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
