import { Component, inject, input, output, signal } from '@angular/core';
import { HttpClient, HttpErrorResponse } from '@angular/common/http';
import { firstValueFrom } from 'rxjs';

interface Snapshot { status: string; reason?: string; message?: string; run?: string; model?: boolean; digest?: string; content?: string }

@Component({
  selector: 'af-draft-review',
  template: `
    <button class="primary" (click)="check(panel)">Review draft</button>
    <dialog #panel aria-labelledby="draft-heading" (close)="clear()">
      <div class="draft-controls">
        <h2 id="draft-heading">SKILL.md</h2>
        <button (click)="panel.close()" autofocus>Close</button>
      </div>
      <p>ddgs-docs · Inactive</p>
      <div aria-live="polite">
        @switch (result().status) {
          @case ('checking') { <p>Checking the file and write receipt…</p> }
          @case ('proposed') {
            <p><strong>Proposal only</strong> · Local Skill Author</p>
            <p>Matches the reviewed DDGS 9.16.1 template. No file created or checked in this chat.</p>
            <p>SHA-256 <code>{{result().digest}}</code></p>
          }
          @case ('pending') {
            <p><strong>Awaiting your decision</strong> · Ollama GPT-OSS 120B</p>
            <p>Only the description and first trigger sentence can vary. Check both before approving.
              Approval creates drafts/ddgs-docs/SKILL.md once. It cannot activate the skill.</p>
            <p>SHA-256 <code>{{result().digest}}</code></p>
          }
          @case ('refused') {
            <p>{{result().message}}</p>
            <p>Reason <code>{{result().reason}}</code></p>
          }
          @case ('rejected') { <p>Rejected. No file created by this proposal.</p> }
          @case ('stale') { <p>The conversation or decision changed. Check again before taking any action.</p> }
          @case ('validated') {
            <p><strong>Validated snapshot</strong> · {{result().model ? "Ollama GPT-OSS 120B" : "Local Skill Author"}}</p>
            <p>Matches this conversation’s write and the approved DDGS 9.16.1 policy. Examples are synthetic. Later edits require a new check.</p>
            <p>SHA-256 <code>{{result().digest}}</code></p>
          }
          @case ('missing') { <p>The reserved draft is missing. Check whether it was moved.</p> }
          @case ('changed') { <p>The file changed since creation. Its digest no longer matches the receipt.</p> }
          @case ('invalid') { <p>The draft failed validation or its location is unsafe. Check the file and directory permissions.</p> }
          @case ('unconfirmed') { <p>No matching write receipt and reservation for this conversation.</p> }
          @case ('denied') { <p>Draft access unavailable. Check the operator grant and conversation.</p> }
          @default { <p>Could not verify the draft. Check the connection and host validator.</p> }
        }
      </div>
      <button class="recheck" [disabled]="result().status === 'checking'" (click)="check(panel)">Check again</button>
      @if (result().status === 'validated' || result().status === 'proposed' || result().status === 'pending') {
        <pre tabindex="0" aria-label="Draft source" [textContent]="result().content"></pre>
      }
      @if (result().status === 'pending') {
        <button (click)="check(panel, 'reject')">Reject</button>
        <button class="primary" (click)="check(panel, 'approve')">Approve this digest and create</button>
      }
    </dialog>`
})
export class DraftReview {
  id = input.required<string>();
  locked = output<void>();
  written = output<string>();
  result = signal<Snapshot>({status: 'checking'});
  private http = inject(HttpClient);
  private ticket = 0;

  clear() {
    this.ticket++;
    this.result.set({status: 'checking'});
  }

  async check(panel: HTMLDialogElement, action?: 'approve' | 'reject') {
    const {status, digest, run} = this.result();
    if (action && (status !== 'pending' || !digest || !run)) return;
    this.clear();
    if (!panel.open) panel.showModal();
    const ticket = this.ticket;
    try {
      const snapshot = await firstValueFrom(this.http.post<Snapshot>(
        '/api/threads/' + this.id() + (action ? '/draft-decision' : '/draft-review'),
        action ? {run, digest, action} : null, {timeout: action ? 40000 : 10000}));
      if (ticket === this.ticket && panel.open) this.result.set(snapshot);
      if (snapshot.status === 'validated' && snapshot.model) this.written.emit(this.id());
    } catch (e) {
      if (ticket !== this.ticket || !panel.open) return;
      if (e instanceof HttpErrorResponse && e.status === 401) return this.locked.emit();
      this.result.set({status: e instanceof HttpErrorResponse && e.status === 404 ? 'denied' :
        e instanceof HttpErrorResponse && e.status === 409 ? 'stale' : 'unavailable'});
    }
  }
}
