import { CodeBlock } from './code-block';
import { NgTemplateOutlet } from '@angular/common';
import { Component, computed, input } from '@angular/core';
import { Lexer, type Token } from 'marked';

// Only absolute, credential-free HTTPS destinations. Never bind the original href.
function destination(raw: string): string | null {
  if (!/^https:\/\/[^/?#]+/i.test(raw) || /[\s\u0000-\u001f\u007f-\u009f\\]/u.test(raw)
      || raw.split(/[/?#]/)[2].includes('@') || /%(?![\da-f]{2})/i.test(raw)) return null;
  try {
    const url = new URL(raw.replaceAll('&amp;', '&'));
    return url.protocol === 'https:' && !url.username && !url.password ? url.href : null;
  } catch {
    return null;
  }
}

function parse(source: string): Token[] | null {
  // Bound lexer input and GFM rectangular expansion before allocating a token tree.
  if (source.length > 16384) return null;
  const lines = source.split(/\r\n?|\n/);
  if (lines.length > 512 || lines.some(line => line.split('|').length > 66)) return null;
  let remaining = 2048;
  let diagrams = 0;
  function bounded(tokens: Token[], depth: number): boolean {
    if (depth > 16 || (remaining -= tokens.length) < 0) return false;
    for (const token of tokens) {
      if (token.type === 'code' && token.lang?.trim().toLowerCase() === 'svg' && ++diagrams > 2)
        Object.assign(token, {limited:true});
      if (token.type === 'table') {
        for (const row of [token.header, ...token.rows]) {
          if ((remaining -= row.length) < 0) return false;
          for (const cell of row) if (!bounded(cell.tokens, depth + 1)) return false;
        }
      } else if (token.type === 'list') {
        if (!bounded(token.items, depth + 1)) return false;
      } else if ('tokens' in token && token.tokens && !bounded(token.tokens, depth + 1)) return false;
      if (token.type === 'link') token.href = destination(token.href) ?? '';
    }
    return true;
  }
  try {
    const tokens = Lexer.lex(source, {gfm: true});
    return bounded(tokens, 0) ? tokens : null;
  } catch {
    return null;
  }
}

@Component({
  selector: 'af-markdown',
  imports: [NgTemplateOutlet, CodeBlock],
  templateUrl: './markdown.html'
})
export class Markdown {
  source = input.required<string>();
  streaming = input(false);
  tokens = computed(() => parse(this.source()));
}
