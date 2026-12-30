"""Materialize a private, disposable test build from the exact reviewed Git tree."""
from io import BytesIO
from pathlib import Path
import subprocess
import sys
import tarfile

from functional import require
from functional_meter import DEEPSEEK

LABEL = 'DeepSeek V4.1 Flash 1214'


def prepare(commit, directory):
    root = Path(__file__).resolve().parents[2]
    require(__debug__ and subprocess.check_output(['git','rev-parse','HEAD'], cwd=root).decode().strip() == commit)
    data = subprocess.check_output(['git','archive','--format=tar',commit], cwd=root)
    directory.mkdir(mode=0o700)
    with tarfile.open(fileobj=BytesIO(data)) as archive:
        archive.extractall(directory, filter='data')

    # The strict built-in route, displayed label and offline SSE producer must
    # agree. Change only fixture build inputs, never HTTP traffic or a checkout.
    def bind(path, old, new):
        target = directory/'web'/path
        text = target.read_text()
        require(text.count(old) == 1)
        target.write_text(text.replace(old,new))

    # The linked answer run spans two individually metered exchanges.
    bind('Host/ReviewEdge.cs', 'Handoff && workspaceFixtureTimeout.HasValue',
         '!Detached && workspaceFixtureTimeout.HasValue')
    # Never allow this disposable build to start as a standalone service.
    bind('Host/Program.cs', 'await WebEntry.Run(args, ProviderClient.Transport);',
         'await Task.FromException(new InvalidOperationException("ProviderFixture only."));')
    bind('Host/Models.cs', 'Add("Ollama", "gpt-oss:120b", "GPT-OSS 120B",',
         f'Add("Ollama", "{DEEPSEEK}", "{LABEL}",')
    bind('Host/DirectoryProfile.cs', '"v1/ollama/gpt-oss:120b"', f'"v1/ollama/{DEEPSEEK}"')
    bind('Client/src/chat.html', 'Ollama · GPT-OSS 120B', 'Ollama · '+LABEL)
    bind('tests/ProviderFixture/Program.cs', ': "gpt-oss:120b";', f': "{DEEPSEEK}";')


if __name__ == '__main__':
    prepare(sys.argv[1], Path(sys.argv[2]))
