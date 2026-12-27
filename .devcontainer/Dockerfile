FROM mcr.microsoft.com/devcontainers/dotnet:1-10.0-noble
USER root
RUN apt-get -o Dir::Etc::sourcelist=sources.list.d/ubuntu.sources -o Dir::Etc::sourceparts=- update && apt-get install -y --no-install-recommends python3 python3-venv \
    && rm -rf /var/lib/apt/lists/* \
    && /usr/bin/python3 -m venv /opt/agentfletch-tools
RUN --mount=type=secret,id=ca_bundle \
    if [ -f /run/secrets/ca_bundle ]; then export PIP_CERT=/run/secrets/ca_bundle; fi; \
    /opt/agentfletch-tools/bin/python -m pip install --disable-pip-version-check --no-cache-dir \
       --only-binary=:all: --no-deps --index-url https://pypi.org/simple uv==0.13.9
ENV PATH="/opt/agentfletch-tools/bin:${PATH}"
USER vscode
RUN python3 --version && python3 -m pip --version && uv --version \
    && uv venv --no-cache --no-python-downloads --python "$(command -v python3)" /tmp/agentfletch-check \
    && /tmp/agentfletch-check/bin/python -c 'import sys; assert sys.prefix != sys.base_prefix' \
    && rm -rf /tmp/agentfletch-check
