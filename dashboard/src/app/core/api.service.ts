import { HttpClient, HttpParams } from '@angular/common/http';
import { Injectable, inject } from '@angular/core';
import { firstValueFrom } from 'rxjs';
import {
  EnqueueResult,
  Health,
  ShiftDetail,
  ShiftPage,
  TranscriptPage,
  Workbench,
} from './models';

export interface ShiftQuery {
  state?: string;
  repo?: string;
  before?: string;
  limit?: number;
}

/** The REST API under /api/v1. The token is added by the HTTP interceptor. */
@Injectable({ providedIn: 'root' })
export class ApiService {
  private readonly http = inject(HttpClient);

  whoami(): Promise<unknown> {
    return firstValueFrom(this.http.get('/api/v1/whoami'));
  }

  listShifts(query: ShiftQuery = {}): Promise<ShiftPage> {
    let params = new HttpParams();
    for (const [key, value] of Object.entries(query)) {
      if (value !== undefined && value !== '') {
        params = params.set(key, String(value));
      }
    }
    return firstValueFrom(this.http.get<ShiftPage>('/api/v1/shifts', { params }));
  }

  getShift(id: string): Promise<ShiftDetail> {
    return firstValueFrom(this.http.get<ShiftDetail>(`/api/v1/shifts/${encodeURIComponent(id)}`));
  }

  getTranscript(id: string, from: number, limit = 200): Promise<TranscriptPage> {
    const params = new HttpParams().set('from', from).set('limit', limit);
    return firstValueFrom(
      this.http.get<TranscriptPage>(`/api/v1/shifts/${encodeURIComponent(id)}/transcript`, { params }),
    );
  }

  enqueue(repo: string, issue: number): Promise<EnqueueResult> {
    return firstValueFrom(this.http.post<EnqueueResult>('/api/v1/shifts', { repo, issue }));
  }

  cancel(id: string): Promise<{ status: string }> {
    return firstValueFrom(this.http.post<{ status: string }>(`/api/v1/shifts/${encodeURIComponent(id)}/cancel`, {}));
  }

  workbenches(): Promise<Workbench[]> {
    return firstValueFrom(this.http.get<Workbench[]>('/api/v1/workbenches'));
  }

  health(): Promise<Health> {
    return firstValueFrom(this.http.get<Health>('/api/v1/health'));
  }
}
