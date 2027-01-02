import { Component, computed, effect, Directive, Injectable, ElementRef, inject, input, Input, signal } from '@angular/core';
import type { Tokens } from 'marked';
import { diagram, type Diagram } from './diagram';

import { highlight, type Span } from './syntax';

const labels = new Map<string,string>();
for (const aliases of ['C# cs csharp', 'Python py', 'JavaScript js jsx', 'TypeScript ts tsx',
    'JSON', 'SQL', 'Bash shell sh', 'HTML htm', 'CSS', 'YAML yml', 'XML', 'SVG', 'Text plain plaintext']) {
  const names = aliases.split(' ');
  for (const name of names) labels.set(name.toLowerCase(), names[0]);
}

function closed(raw: string) {
  const lines = raw.trimEnd().split('\n');
  const open = /^ {0,3}(`{3,}|~{3,})/.exec(lines[0]);
  const end = /^ {0,3}(`{3,}|~{3,})$/.exec(lines.at(-1)!);
  return !!(lines.length > 1 && open && end && end[1].startsWith(open[1]));
}

// One budget shared by the whole page, including restored messages. Never
// evict a preview while someone is reading it.
@Injectable({providedIn:'root'})
class PreviewBudget {
  active = 0;
}

@Directive({selector: 'canvas[afPixels]'})
class Pixels {
  private canvas = inject(ElementRef<HTMLCanvasElement>).nativeElement;
  @Input() set afPixels(image: HTMLCanvasElement) {
    this.canvas.width = image.width;
    this.canvas.height = image.height;
    this.canvas.getContext('2d')!.drawImage(image, 0, 0);
    image.width = image.height = 0;
  }
}

@Component({
  selector: 'af-code',
  imports: [Pixels],
  template: `
    <div class="code-bar">
      <span>{{label()}}</span>
      @if (preview()?.pixels) {
        <button type="button" [attr.aria-expanded]="expanded()" (click)="expanded.set(!expanded())">
          {{expanded() ? 'Hide source' : 'Show source'}}
        </button>
      }
      <button type="button" (click)="copy()" [disabled]="streaming()">Copy source</button>
    </div>
    <div aria-live="polite">{{status()?.source === block().text ? status()?.message : ''}}</div>
    @if (preview(); as svg) {
      @if (svg.pixels) {
        <canvas role="img" [attr.aria-label]="svg.label" [afPixels]="svg.pixels"></canvas>
      } @else { <div class="code-note">{{svg.reason}}</div> }
    }
    @if (!preview()?.pixels || expanded()) {
      <pre tabindex="0" role="region" aria-label="Code block"><code>@if (tokens(); as spans) {@for (s of spans; track $index) {<span [attr.data-tone]="s.tone">{{s.text}}</span>}} @else {<ng-container>{{block().text}}</ng-container>}</code></pre>
    }
  `
})
export class CodeBlock {
  block = input.required<Tokens.Code & {limited?: boolean}>();
  streaming = input.required<boolean>();
  label = computed(() => labels.get(this.block().lang?.trim().toLowerCase() ?? '') ?? 'Text');
  expanded = signal(false);
  status = signal<{source:string; message:string} | null>(null);
  private budget = inject(PreviewBudget);
  preview = signal<Diagram | null>(null);
  private paint(): Diagram | null {
    const block = this.block();
    if (this.label() !== 'SVG' || this.streaming()) return null;
    if (!closed(block.raw)) return {reason:'Close the SVG fence on its own line.'};
    if (block.limited) return {reason:'Only the first two SVG blocks per reply can be previewed.'};
    if (this.budget.active >= 6) return {reason:'Six previews are already open. Use the source below.'};
    return diagram(block.text);
  }
  tokens = signal<Span[] | null>(null);
  constructor() {
    effect(cleanup => {
      const diagram = this.paint();
      if (diagram?.pixels) {
        this.budget.active++;
        cleanup(() => { this.budget.active--; });
      }
      this.preview.set(diagram);
    });
    effect(cleanup => {
      this.tokens.set(null);
      const label = this.label();
      const {text:source, raw} = this.block();
      if (this.streaming() || label === 'Text' || label === 'SVG' || source.length > 8192 || !closed(raw)) return;
      const cancel = highlight({label, source, done: spans => this.tokens.set(spans)});
      if (cancel) cleanup(cancel);
    });
  }
  async copy() {
    const source = this.block().text;
    try {
      await navigator.clipboard.writeText(source);
      this.status.set({source, message:'Copied'});
    } catch {
      this.expanded.set(true);
      this.status.set({source, message:'Select the source and copy it manually.'});
    }
  }
}
