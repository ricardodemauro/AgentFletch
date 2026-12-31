"""One background assignment with automatic worker wakes and no concurrent parent inputs."""
from functools import partial
import sys

import linked_check as linked
from linked_check import POSITIONS

EDGE = 'detached'
PROMPT = 'Review release checks. Use detach_task for Analyst with zero history. '+linked.INSTRUCTIONS
FIRST = '5b5ceb8185696b756031bfec96bed160f7693fafc2def7dd1fceea9586f42c41'
if linked.POLICY == linked.EXTENDED:
    FIRST = '5ab40d0d16c7db1497d5f2e5d1d2de2d1d3cd64a23c74850e7274585bcc96123'
SCOPES = (FIRST, linked.SCOPES[1], '3d3c69e9b989a50706cc23129e6717c286da92cccd698454cb4638b66f427021',
          linked.READER, linked.READER, '4cc34297b8050162ae4d23690117c26ed93e67682e6162673c9cfde53306167c')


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
