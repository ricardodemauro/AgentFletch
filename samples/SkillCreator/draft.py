"""Reserve or validate a skill draft in a private, stable Linux host directory."""
import argparse
import hashlib
import json
from pathlib import Path
import os
import re
import stat
from contextlib import contextmanager

SLUG = re.compile(r"[a-z0-9]+(?:-[a-z0-9]+)*")
DIRECTORY = os.O_RDONLY | os.O_DIRECTORY | os.O_NOFOLLOW
MAX_BYTES = 8192


def require(ok, reason):
    if not ok:
        raise ValueError(reason)


@contextmanager
def private_directory(root):
    # Resolve each directory component without following symlinks.
    require(root.startswith("/") and root != "/", "expected absolute private root")
    fd = os.open("/", DIRECTORY)
    try:
        for part in root[1:].split("/"):
            require(part not in ("", ".", ".."), "invalid root component")
            child = os.open(part, DIRECTORY, dir_fd=fd)
            os.close(fd)
            fd = child
        info = os.fstat(fd)
        require(info.st_uid == os.geteuid() and info.st_mode & 0o077 == 0, "root must be private")
        yield fd
    finally:
        os.close(fd)


def check_text(name, data):
    text = data.decode("utf-8")
    require(all(c == "\n" or c.isprintable() for c in text), "unexpected control character")
    lines = text.splitlines()
    require(len(lines) >= 5 and lines[0] == lines[3] == "---"
            and lines[1] == f"name: {name}"
            and re.fullmatch(r"description: [A-Za-z0-9](?:[A-Za-z0-9 ,.-]|(?<=[A-Za-z])_(?=[A-Za-z])){3,159}", lines[2]),
            "expected name and plain description frontmatter")
    sections = [i for i in range(4, len(lines)) if lines[i].startswith("## ")]
    require([lines[i] for i in sections] ==
            ["## Trigger", "## Instructions", "## Example", "## Failures", "## Tests"],
            "missing or unordered sections")
    for start, end in zip(sections, sections[1:] + [len(lines)]):
        require(any(line.strip() for line in lines[start+1:end]), "empty section")


def unique_object(pairs):
    obj = dict(pairs)
    require(len(obj) == len(pairs), "duplicate example field")
    return obj


def check_search_examples(data):
    """Compare data, never execute examples. Prose still needs independent review."""
    text = data.decode("utf-8")
    examples = text.partition("\n## Example\n")[2].partition("\n## Failures\n")[0]
    blocks = re.findall(r"^ *```json *\n(.*?)^ *``` *$", examples, re.M | re.S | re.I)
    require(len(blocks) == 3, "expected request, success and challenge JSON blocks")
    contract = json.loads(Path(__file__).with_name("search-contract.json").read_bytes())
    for key, block in zip(("request", "success", "challenge"), blocks):
        try:
            value = json.loads(block, object_pairs_hook=unique_object)
        except (json.JSONDecodeError, RecursionError):
            raise ValueError("invalid example JSON") from None
        require(value == contract[key], f"incorrect search_web {key} example")
        if key == "request":
            require(type(value["limit"]) is int, "search limit must be an integer")
    tests = text.partition("\n## Tests\n")[2]
    require(all(re.search(rf"\b{code}\b", tests) for code in (200, 202)), "missing HTTP fixture coverage")
    # Reject explicit reversals. Negation, omitted context and other free prose
    # still require the host's independent review before registration.
    require(not re.search(r"\b(?:HTTP\s+)?202\s+(?:is|means|indicates|signals|returns)\s+"
                          r"(?:a\s+)?(?:success(?:ful)?|valid hits)\b", text, re.I),
            "contradictory challenge guidance")


def draft(action, root, name):
    require(len(name) <= 64 and SLUG.fullmatch(name), "invalid skill name")
    with private_directory(root) as parent:
        if action == "reserve":
            os.mkdir(name, mode=0o700, dir_fd=parent)
            return "reserved"
        require(action == "validate", "unknown operation")
        child = os.open(name, DIRECTORY, dir_fd=parent)
        try:
            info = os.fstat(child)
            require(info.st_uid == os.geteuid() and info.st_mode & 0o077 == 0, "draft must be private")
            entry = os.stat("SKILL.md", dir_fd=child, follow_symlinks=False)
            require(os.listdir(child) == ["SKILL.md"], "expected only SKILL.md")
            require(stat.S_ISREG(entry.st_mode) and entry.st_nlink == 1, "expected unlinked regular file")
            fd = os.open("SKILL.md", os.O_RDONLY | os.O_NOFOLLOW | os.O_NONBLOCK, dir_fd=child)
            with os.fdopen(fd, "rb") as file:
                opened = os.fstat(fd)
                require(os.path.samestat(entry, opened) and opened.st_nlink == 1, "draft changed")
                data = file.read(MAX_BYTES + 1)
                require(len(data) == opened.st_size <= MAX_BYTES, "oversized or changed draft")
                check_text(name, data)
                if name == "ddgs-docs":
                    check_search_examples(data)
                return hashlib.sha256(data).hexdigest()
        finally:
            os.close(child)


def review(root, name, claim):
    """Only the local host's single DDGS reservation. Never emit file contents."""
    require(name == "ddgs-docs" and claim and re.fullmatch("[0-9a-f]{32}", claim), "expected DDGS claim")
    with private_directory(root) as parent:
        try:
            path = "ddgs-docs-v1.claim"
            entry = os.stat(path, dir_fd=parent, follow_symlinks=False)
            require(stat.S_ISREG(entry.st_mode) and entry.st_nlink == 1, "unsafe claim")
            fd = os.open(path, os.O_RDONLY | os.O_NOFOLLOW | os.O_NONBLOCK, dir_fd=parent)
            with os.fdopen(fd, "rb") as file:
                require(os.path.samestat(entry, os.fstat(fd)) and file.read(17).hex() == claim, "wrong claim")
        except (OSError, ValueError):
            return "unconfirmed"
    try:
        return draft("validate", os.path.join(root, "drafts"), name)
    except FileNotFoundError:
        return "missing"
    except (OSError, ValueError):
        return "invalid"


if __name__ == "__main__":
    cli = argparse.ArgumentParser(description=__doc__)
    cli.add_argument("action", choices=["reserve", "validate", "review"])
    cli.add_argument("root", help="absolute host-owned mode 0700 authoring directory")
    cli.add_argument("name", help="lowercase letters and digits separated by single hyphens")
    cli.add_argument("--claim", help="host reservation bytes in hex for review")
    args = cli.parse_args()
    try:
        if args.action == "review":
            print(review(args.root, args.name, args.claim))
        else:
            require(args.claim is None, "unexpected claim")
            print(draft(args.action, args.root, args.name))
    except FileExistsError:
        cli.error("draft already exists")
    except OSError:
        cli.error("missing, linked or inaccessible entry")
    except UnicodeError:
        cli.error("invalid UTF-8")
    except ValueError as error:
        cli.error(str(error))
