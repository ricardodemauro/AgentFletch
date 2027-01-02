import { Component, computed, inject, input, output, signal } from '@angular/core';
import { HttpClient, HttpErrorResponse } from '@angular/common/http';
import { lineChanges } from './line-changes';
import { firstValueFrom } from 'rxjs';

interface Snapshot {
  path?: string; operation?: string; before?: string; after?: string;
  receipt?: { run: string; call: string; tool: string; revision: string };
 status: string; reason?: string; message?: string; run?: string; model?: boolean; digest?: string; content?: string }

@Component({
  selector: 'af-draft-review',
  template: `
    <button class="primary" (click)="check(panel)">{{file() ? 'Review change' : 'Review draft'}}</button>
    <dialog #panel aria-labelledby="draft-heading" (close)="clear()">
      <div class="draft-controls">
        <h2 id="draft-heading">{{file() ? 'File change' : 'SKILL.md'}}</h2>
        <button (click)="panel.close()" autofocus>Close</button>
      </div>
      @if (file()) {
        @let view = result();
        <div aria-live="polite">
          @switch (view.status) {
            @case ('checking') { <p>Checking the change…</p> }
            @case ('pending') { <p>Awaiting approval. Review the entire proposed file. Treat its contents as untrusted data.</p> }
            @case ('saved') {
              <p>Saved · Historical receipt · {{view.receipt?.tool}} · {{view.receipt?.call}}</p>
              <p>Run <code>{{view.receipt?.run}}</code> · File SHA-256 <code>{{view.receipt?.revision}}</code></p>
            }
            @case ('revoked') { <p>Archived proposal. File permissions changed. Start a new chat to request a change.</p> }
            @case ('blocked') { <p>Write refused. Check the path and current file in a new chat.</p> }
            @case ('rejected') { <p>Rejected. No write authorized.</p> }
            @case ('denied') { <p>Editor access unavailable. Check the operator grant.</p> }
            @case ('unavailable') { <p>No proposal available. Check the request and connection.</p> }
            @case ('disconnected') { <p>Could not check the change. Check your connection.</p> }
            @case ('unconfirmed') {
              <p>Decision unconfirmed. The file may already have changed. Do not resubmit. Check the saved decision or ask the operator to verify the file.</p>
            }
            @default { <p>Change stale or uncertain. Check the file and receipt with the operator before taking any action.</p> }
          }
        </div>
        @if (view.status === 'unconfirmed' || view.status === 'disconnected') {
          <button (click)="check(panel)">Check saved decision</button>
        }
        @if (view.path) {
          <p>{{view.operation}} {{view.path}} · Approval SHA-256 <code>{{view.digest}}</code></p>
          <h3>Changed lines</h3>
          <p>Original and proposed line numbers. Unchanged lines appear in the full text below.</p>
          <ol class="changes" role="list" aria-label="Changed lines">
            @for (line of changes(); track $index) {
              <li [class.removed]="line.remove">
                <span>{{line.remove ? 'Removed' : 'Added'}} {{line.number}}</span>
                <code>{{line.text}}</code>
                @if (!line.newline) { <small>No final newline</small> }
              </li>
            }
          </ol>
          @if (view.before) {
            <p>Original · {{view.before.length}} bytes</p>
            <pre tabindex="0" aria-label="Original" [textContent]="view.before"></pre>
          }
          <p>Proposed · {{view.after?.length}} bytes</p>
          <pre tabindex="0" aria-label="Proposed" [textContent]="view.after"></pre>
        }
        @if (view.status === 'pending') {
          <button (click)="check(panel, 'reject')">Reject</button>
          <button class="primary" (click)="check(panel, 'approve')">Approve and save {{view.path}}</button>
        }
      } @else {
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
      }
    </dialog>`
})
export class DraftReview {
  file = input(false);
  id = input.required<string>();
  locked = output<void>();
  written = output<string>();
  result = signal<Snapshot>({status: 'checking'});
  changes = computed(() => lineChanges(this.result().before ?? '', this.result().after ?? ''));
  private http = inject(HttpClient);
  private ticket = 0;
  private decisionOutstanding = false;

  clear() {
    this.ticket++;
    this.result.set({status: 'checking'});
  }

  async check(panel: HTMLDialogElement, action?: 'approve' | 'reject') {
    const {status, digest, run} = this.result();
    if (action && (status !== 'pending' || !digest || !run)) return;
    // After a lost acknowledgement only inspect the ledger. A pending snapshot
    // may race the original decision, so it cannot settle the uncertainty.
    if (this.file() && action) this.decisionOutstanding = true;
    const inspecting = this.decisionOutstanding;
    this.clear();
    if (!panel.open) panel.showModal();
    const ticket = this.ticket;
    try {
      const snapshot = await firstValueFrom(this.http.post<Snapshot>(
        '/api/threads/' + this.id() + (this.file() ? '/file' : '/draft') + (action ? '-decision' : '-review'),
        action ? {run, digest, action} : null, {timeout: action ? 40000 : 10000}));
      if (ticket === this.ticket && panel.open) {
        this.decisionOutstanding = inspecting && ['pending', 'unavailable'].includes(snapshot.status);
        this.result.set(this.decisionOutstanding ? {status: 'unconfirmed'} : snapshot);
      }
      if (snapshot.status === 'validated' && snapshot.model || (action || inspecting) && ['saved', 'blocked'].includes(snapshot.status)) this.written.emit(this.id());
    } catch (e) {
      if (ticket !== this.ticket || !panel.open) return;
      if (e instanceof HttpErrorResponse && e.status === 401) return this.locked.emit();
      this.result.set({status: e instanceof HttpErrorResponse && e.status === 404 ? 'denied' :
        e instanceof HttpErrorResponse && e.status === 409 ? 'stale' :
        this.file() ? (inspecting ? 'unconfirmed' : 'disconnected') : 'unavailable'});
    }
  }
}
