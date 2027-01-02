import hljs from 'highlight.js/lib/core';
import csharp from 'highlight.js/lib/languages/csharp';
import python from 'highlight.js/lib/languages/python';
import javascript from 'highlight.js/lib/languages/javascript';
import typescript from 'highlight.js/lib/languages/typescript';
import json from 'highlight.js/lib/languages/json';
import sql from 'highlight.js/lib/languages/sql';
import bash from 'highlight.js/lib/languages/bash';
import xml from 'highlight.js/lib/languages/xml';
import css from 'highlight.js/lib/languages/css';
import yaml from 'highlight.js/lib/languages/yaml';

const grammars = { 'C#': csharp, Python: python, JavaScript: javascript, TypeScript: typescript,
  JSON: json, SQL: sql, Bash: bash, HTML: xml, XML: xml, CSS: css, YAML: yaml };
for (const [name, grammar] of Object.entries(grammars)) hljs.registerLanguage(name.toLowerCase(), grammar);

// Only consume the pinned emitter's text tree. Ignore generated HTML entirely.
// A grammar or tree change must preserve every character or we use plain text.
interface Node { scope?: string; children: (string | Node)[] }
const tones = new Map<string,string>();
for (const group of ['keyword meta selector-tag name', 'number literal symbol', 'string regexp',
    'comment quote', 'title built_in type selector-class', 'attr attribute variable property']) {
  const names = group.split(' ');
  for (const name of names) tones.set(name, names[0]);
}
addEventListener('message', ({data: {label, source}}) => {
  try {
    if (!Object.hasOwn(grammars,label) || source.length > 8192) throw new Error();
    const result = hljs.highlight(source, {language: label.toLowerCase()});
    const spans: {tone: string; text: string}[] = [];
    let remaining = 2048;
    function collect(value: string | Node, depth = 0, tone = '') {
      if (--remaining < 0 || depth > 24) throw new Error();
      if (typeof value === 'string') {
        spans.push({tone, text:value});
      } else {
        const kind = tones.get(value.scope?.split('.')[0] ?? '') ?? tone;
        for (const child of value.children) collect(child, depth + 1, kind);
      }
    }
    collect((result._emitter as unknown as {rootNode: Node}).rootNode);
    postMessage(spans.map(s => s.text).join('') === source ? spans : null);
  } catch { postMessage(null); }
});
