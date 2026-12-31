// Inputs are bounded by the editor to 2 KiB and at most 200 lines per side.
// Keep LF in the comparison so adding/removing the final newline is visible.
export function lineChanges(before: string, after: string) {
  const lines = (s: string) => s.match(/[^\n]*\n|[^\n]+$/g) ?? [];
  const a = lines(before), b = lines(after);
  const common = Array.from({length: a.length + 1}, () => new Uint16Array(b.length + 1));
  for (let i = a.length - 1; i >= 0; --i) {
    for (let j = b.length - 1; j >= 0; --j) {
      common[i][j] = a[i] === b[j] ? 1 + common[i+1][j+1] : Math.max(common[i+1][j], common[i][j+1]);
    }
  }

  const changes = [];
  let i = 0, j = 0;
  while (i < a.length || j < b.length) {
    if (a[i] === b[j]) { i++; j++; continue; }
    const remove = i < a.length && (j === b.length || common[i+1][j] >= common[i][j+1]);
    const line = remove ? a[i++] : b[j++];
    changes.push({remove, number: remove ? i : j, text: line.replace(/\n$/, ''), newline: line.endsWith('\n')});
  }
  return changes;
}
