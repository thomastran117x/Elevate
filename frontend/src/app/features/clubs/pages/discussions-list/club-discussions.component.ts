import { Component, OnDestroy, OnInit, ChangeDetectionStrategy } from '@angular/core';
import { CommonModule } from '@angular/common';
import { FormsModule } from '@angular/forms';
import { ActivatedRoute, Router, RouterModule } from '@angular/router';
import { Store } from '@ngrx/store';
import { Subject, finalize, takeUntil } from 'rxjs';

import { getApiClientMessage } from '../../../../core/api/models/api-client-error.model';
import { User } from '../../../../core/stores/user.model';
import { selectUser } from '../../../../core/stores/user.selectors';
import { ClubDiscussionsService } from '../../services/club-discussions.service';
import { ClubsService } from '../../services/clubs.service';
import { ClubDiscussion, discussionAuthorName } from '../../models/club-discussion.types';
import { isClubStaff } from '../../models/club.types';
import { ThreadComponent } from '../../components/thread/thread.component';
import {
  ThreadDataSource,
  createDiscussionThreadSource,
} from '../../components/thread/thread-data-source';
import { ThreadDisplayItem } from '../../components/thread/thread-item';
import { DiscussionRepliesService } from '../../services/discussion-replies.service';
import { ConfirmDialogComponent } from '../../../../shared/components/confirm-dialog/confirm-dialog.component';

@Component({
  selector: 'app-club-discussions',
  standalone: true,
  imports: [CommonModule, FormsModule, RouterModule, ThreadComponent, ConfirmDialogComponent],
  changeDetection: ChangeDetectionStrategy.Eager,
  templateUrl: './club-discussions.component.html',
})
export class ClubDiscussionsComponent implements OnInit, OnDestroy {
  readonly titleMax = 150;
  readonly descriptionMax = 2000;
  readonly pageSize = 20;

  clubId = 0;
  discussions: ClubDiscussion[] = [];
  totalCount = 0;
  totalPages = 0;
  currentPage = 1;

  loading = false;
  loadingMore = false;
  error = '';
  success = '';

  currentUser: User | null = null;
  isMember = false;
  isStaff = false;

  showEditor = false;
  editingId: number | null = null;
  saving = false;
  form = { title: '', description: '' };
  readonly expandedDiscussionIds = new Set<number>();

  /** The discussion a moderator is removing, while the reason dialog is open. */
  removing: ClubDiscussion | null = null;
  removalReason = '';
  removalBusy = false;
  /** The item the reason was typed for. Reopening it keeps the reason; another item starts empty. */
  private removalTargetId: number | null = null;

  private readonly destroy$ = new Subject<void>();
  private readonly threadSources = new Map<number, ThreadDataSource<ThreadDisplayItem>>();
  private requestVersion = 0;

  constructor(
    private route: ActivatedRoute,
    private router: Router,
    private store: Store,
    private discussionsService: ClubDiscussionsService,
    private clubsService: ClubsService,
    private repliesService: DiscussionRepliesService,
  ) {}

  /**
   * Cached per discussion: the thread component treats a new `source` reference as "you are
   * looking at a different thread now" and resets, so this must be stable across renders.
   */
  threadSource(discussionId: number): ThreadDataSource<ThreadDisplayItem> {
    let source = this.threadSources.get(discussionId);
    if (!source) {
      source = createDiscussionThreadSource(this.repliesService, this.clubId, discussionId);
      this.threadSources.set(discussionId, source);
    }
    return source;
  }

  ngOnInit(): void {
    this.store
      .select(selectUser)
      .pipe(takeUntil(this.destroy$))
      .subscribe((user) => {
        this.currentUser = user;
        if (this.clubId) this.fetchAccess();
      });

    this.route.paramMap.pipe(takeUntil(this.destroy$)).subscribe((params) => {
      const id = Number(params.get('clubId'));
      this.clubId = id > 0 ? id : 0;
      this.fetchAccess();
      this.resetAndFetch();
    });
  }

  ngOnDestroy(): void {
    this.destroy$.next();
    this.destroy$.complete();
  }

  /**
   * Mirrors the server's `IsMemberOrStaffAsync`: members may start a discussion, and so
   * may owners/staff/admins. Staff are checked separately because they have no
   * `FollowClub` row — the owner of a private club in particular can never join through
   * the normal flow, so membership alone would hide the control from them.
   */
  get canStartDiscussion(): boolean {
    return !!this.currentUser && (this.isMember || this.isStaff);
  }

  isAuthor(discussion: ClubDiscussion): boolean {
    return !!this.currentUser && discussion.userId === this.currentUser.Id;
  }

  /** Staff and admins may remove someone else's discussion; the server checks their rank. */
  canRemove(discussion: ClubDiscussion): boolean {
    return this.isStaff && !!this.currentUser && !this.isAuthor(discussion);
  }

  openRemove(discussion: ClubDiscussion): void {
    this.error = '';
    this.success = '';
    if (this.removalTargetId !== discussion.id) {
      this.removalReason = '';
      this.removalTargetId = discussion.id;
    }
    this.removing = discussion;
  }

  resolveRemove(confirmed: boolean): void {
    const discussion = this.removing;
    if (!confirmed || !discussion) {
      this.removing = null;
      return;
    }

    this.removalBusy = true;
    this.discussionsService
      .deleteDiscussion(this.clubId, discussion.id, this.removalReason.trim())
      .pipe(
        takeUntil(this.destroy$),
        finalize(() => (this.removalBusy = false)),
      )
      .subscribe({
        next: () => {
          this.removing = null;
          this.success = 'Discussion removed.';
          this.resetAndFetch();
        },
        error: (err) => {
          this.removing = null;
          this.error = getApiClientMessage(err, 'Unable to remove the discussion.');
        },
      });
  }

  authorDisplay(discussion: ClubDiscussion): string {
    return discussionAuthorName(discussion);
  }

  formatDate(iso: string): string {
    return new Date(iso).toLocaleDateString('en-CA', {
      month: 'short',
      day: 'numeric',
      year: 'numeric',
    });
  }

  goBack(): void {
    this.router.navigate(['/clubs', this.clubId]);
  }

  openCreate(): void {
    this.editingId = null;
    this.form = { title: '', description: '' };
    this.error = '';
    this.success = '';
    this.showEditor = true;
  }

  openEdit(discussion: ClubDiscussion): void {
    this.editingId = discussion.id;
    this.form = { title: discussion.title, description: discussion.description };
    this.error = '';
    this.success = '';
    this.showEditor = true;
  }

  cancelEditor(): void {
    this.showEditor = false;
    this.editingId = null;
    this.form = { title: '', description: '' };
  }

  saveDiscussion(): void {
    const title = this.form.title.trim();
    const description = this.form.description.trim();

    if (!title || !description) {
      this.error = 'Title and description are required.';
      return;
    }

    this.saving = true;
    this.error = '';

    const request$ =
      this.editingId != null
        ? this.discussionsService.updateDiscussion(this.clubId, this.editingId, {
            title,
            description,
          })
        : this.discussionsService.createDiscussion(this.clubId, { title, description });

    const wasEditing = this.editingId != null;

    request$
      .pipe(
        takeUntil(this.destroy$),
        finalize(() => (this.saving = false)),
      )
      .subscribe({
        next: () => {
          this.success = wasEditing ? 'Discussion updated.' : 'Discussion started.';
          this.cancelEditor();
          this.resetAndFetch();
        },
        error: (err) => {
          this.error = getApiClientMessage(err, 'Unable to save the discussion.');
        },
      });
  }

  deleteDiscussion(discussion: ClubDiscussion): void {
    this.error = '';
    this.success = '';

    this.discussionsService
      .deleteDiscussion(this.clubId, discussion.id)
      .pipe(takeUntil(this.destroy$))
      .subscribe({
        next: () => {
          this.success = 'Discussion deleted.';
          this.resetAndFetch();
        },
        error: (err) => {
          this.error = getApiClientMessage(err, 'Unable to delete the discussion.');
        },
      });
  }

  toggleReplies(discussionId: number): void {
    if (this.expandedDiscussionIds.has(discussionId)) {
      this.expandedDiscussionIds.delete(discussionId);
    } else {
      this.expandedDiscussionIds.add(discussionId);
    }
  }

  repliesExpanded(discussionId: number): boolean {
    return this.expandedDiscussionIds.has(discussionId);
  }

  updateReplyCount(discussion: ClubDiscussion, count: number): void {
    discussion.replyCount = count;
  }

  loadMore(): void {
    if (this.currentPage >= this.totalPages || this.loadingMore) return;
    this.currentPage++;
    this.fetch(true);
  }

  private fetchAccess(): void {
    if (!this.clubId || !this.currentUser) {
      this.isMember = false;
      this.isStaff = false;
      return;
    }

    this.clubsService
      .getMembershipStatus(this.clubId)
      .pipe(takeUntil(this.destroy$))
      .subscribe({
        next: (isMember) => (this.isMember = isMember),
        error: () => (this.isMember = false),
      });

    // `canManage` also covers admins, who carry no per-club owner/staff flag.
    this.clubsService
      .getClub(this.clubId)
      .pipe(takeUntil(this.destroy$))
      .subscribe({
        next: (response) => (this.isStaff = isClubStaff(response.data ?? null)),
        error: () => (this.isStaff = false),
      });
  }

  private resetAndFetch(): void {
    this.currentPage = 1;
    this.discussions = [];
    this.fetch(false);
  }

  private fetch(append: boolean): void {
    if (!this.clubId) return;

    const version = ++this.requestVersion;
    if (append) {
      this.loadingMore = true;
    } else {
      this.loading = true;
      this.error = '';
    }

    this.discussionsService
      .getDiscussions(this.clubId, this.currentPage, this.pageSize)
      .pipe(takeUntil(this.destroy$))
      .subscribe({
        next: (response) => {
          if (version !== this.requestVersion) return;
          const data = response.data ?? null;
          if (data) {
            this.discussions = append ? [...this.discussions, ...data.items] : data.items;
            this.totalCount = data.totalCount;
            this.totalPages = data.totalPages || Math.ceil(data.totalCount / this.pageSize);
          }
          this.loading = false;
          this.loadingMore = false;
        },
        error: (err) => {
          if (version !== this.requestVersion) return;
          // Roll the page back so a retry re-requests the page that failed instead of
          // skipping it and leaving a hole in the accumulated list.
          if (append) this.currentPage--;
          this.error = getApiClientMessage(err, 'Failed to load discussions.');
          this.loading = false;
          this.loadingMore = false;
        },
      });
  }
}
