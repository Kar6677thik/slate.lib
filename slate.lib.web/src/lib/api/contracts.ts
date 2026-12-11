import { z } from "zod";
import type { AskRequest, AskStreamEvent } from "@/lib/intelligence/ask-types";
export type { AskPolicy, AskRequest, AskScope, AskScopeKind, AskSource, AskStreamEvent, AskTurn } from "@/lib/intelligence/ask-types";
export type { ProjectBrainSnapshot, ProjectEvidence, ProjectSynthesis, ProjectTimelineEvent } from "@/lib/intelligence/project-brain";
export type { EvolutionConfidence, EvolutionCurrentView, EvolutionEvent, EvolutionEventType, EvolutionScope, EvolutionSnapshot, EvolutionSource, EvolutionSynthesis } from "@/lib/intelligence/evolution";
export type { KnowledgeClaim, KnowledgeDiagnostics, KnowledgeIssue, KnowledgeReview, KnowledgeSnapshot, ReviewState } from "@/lib/intelligence/knowledge-issues";
export type { KnowledgeOverlap, OverlapDiagnostics, OverlapKind, OverlapNote, OverlapReviewState, OverlapSection, OverlapSnapshot } from "@/lib/intelligence/overlap";
export type { LinkDiagnostics, LinkOpportunitySnapshot, LinkSuggestion, LinkSuggestionStatus, LinkSuggestionType, LinkTarget } from "@/lib/intelligence/smart-links";
export type { ConceptDiagnostics, ConceptIdentityReview, ConceptKind, ConceptMember, ConceptPageSnapshot, ConceptRelationship, ConceptRelationshipType, ConceptSnapshot, ConceptStrength, KnowledgeConcept } from "@/lib/intelligence/concepts";
export type { HealthCategory, HealthEvidence, HealthFilters, HealthPriority, HealthReviewInput, HealthReviewState, HealthTargetWorkspace, LibraryHealthItem, LibraryHealthResponse } from "@/lib/intelligence/health";
export type { GapAction, GapCoverageLevel, GapCoverageSource, GapDiagnostics, GapFilters, GapImportance, GapReviewState, GapReviews, GapWorkspace, KnowledgeGap, KnowledgeGapKind, KnowledgeGapResponse } from "@/lib/intelligence/knowledge-gaps";
export type { InboxAction, InboxContentType, InboxReviewState, InboxTriageAnalysis, InboxTriageDiagnostics, InboxTriageRelatedNote, InboxTriageSnapshot, InboxTriageSuggestion, SuggestionReviewState, TriageConfidence } from "@/lib/intelligence/inbox-triage";
export const noteSchema = z.object({
  id: z.string().uuid(),
  path: z.string(),
  title: z.string(),
  markdown: z.string(),
  revision: z.string(),
});
export type Note = z.infer<typeof noteSchema>;
export interface Entry {
  name: string;
  path: string;
  isDirectory: boolean;
  id: string | null;
  title: string | null;
}
export interface FolderPage {
  path: string;
  entries: Entry[];
  nextPage: number | null;
}
export interface Status {
  libraryId: string;
  noteCount: number;
  serverVersion: string;
  git?: { state: string; pending: boolean; detail?: string };
  indexState: string;
}
export interface SearchHit {
  id: string;
  title: string;
  path: string;
  snippet: string;
  revision: string;
  score?: number;
}
export interface SearchPage {
  query: string;
  page: number;
  pageSize: number;
  total: number;
  results: SearchHit[];
  searchVersion?: number;
}
export type SearchMode = "hybrid" | "lexical" | "semantic";
export interface HybridSearchHit extends SearchHit {
  heading?: string | null;
  match: "keyword" | "meaning" | "both";
  explanation?: {
    lexicalRank?: number;
    semanticRank?: number;
    fusedScore: number;
    matchedFields: string[];
    chunkId?: string;
    matchedHeading?: string | null;
  };
}
export interface HybridSearchPage extends Omit<SearchPage, "results"> {
  mode: SearchMode;
  effectiveMode: SearchMode;
  results: HybridSearchHit[];
  degraded?: string;
}
export interface IntelligenceStatus {
  enabled: boolean;
  state: "ready" | "pending" | "indexing" | "unavailable" | "failed";
  provider: string;
  model: string;
  dimensions: number;
  noteCount: number;
  totalNotes: number;
  chunkCount: number;
  pendingJobs: number;
  failedJobs: number;
  embeddedThisRun: number;
  reusedThisRun: number;
  failedChunksThisRun: number;
  lastIndexedAt: string | null;
  lastError: string | null;
  askEnabled: boolean;
  generationProvider: string;
  generationModel: string;
  askDefaultPolicy: "strict";
  askRequestsThisRun: number;
  askRetrievedChunksThisRun: number;
  askInputTokensThisRun?: number;
  askOutputTokensThisRun?: number;
  askActiveRequests: number;
  askMaxConcurrent: number;
}

export type AskStreamHandler = (event: AskStreamEvent) => void;
export type AskPayload = AskRequest;
export interface NoteLink {
  raw: string;
  target: string;
  label?: string;
  heading?: string;
  state: string;
  targetId: string | null;
  targetPath: string | null;
  targetTitle: string | null;
  kind: string;
}
export interface Links {
  noteId: string;
  outgoing: NoteLink[];
  backlinks: {
    sourceId: string;
    sourceTitle: string;
    sourcePath: string;
    heading?: string | null;
  }[];
}
export interface HistoryEntry {
  commit: string;
  timestamp: string;
  message: string;
  author: string;
}
export interface HistoricalNote {
  id: string;
  path: string;
  title: string;
  markdown: string;
  timestamp: string;
  message: string;
  commit: string;
}
export interface Asset {
  id: string;
  originalFilename: string;
  contentType: string;
  byteSize: number;
  extension: string;
  inlineImage: boolean;
}
export interface Mutation {
  path: string;
  isDirectory: boolean;
  id: string | null;
  affectedItems: number;
}
export interface Connection {
  server: string;
  token: string;
}

export interface LinkIssue {
  sourceId: string;
  sourceTitle: string;
  sourcePath: string;
  sourceRevision: string;
  link: NoteLink & { start: number; length: number; candidates?: string[] };
}
export interface LinkIssuePage {
  page: number;
  total: number;
  results: LinkIssue[];
}
export interface LinkReplacement {
  start: number;
  length: number;
  original: string;
  proposed: string;
  targetId: string;
  targetPath: string;
}
export interface NoteTextPreview {
  id: string;
  path: string;
  revision: string;
  originalMarkdown: string;
  proposedMarkdown: string;
  changes: LinkReplacement[];
}
export interface BulkItem {
  sourcePath: string;
  destinationPath: string | null;
  isDirectory: boolean;
}
export interface BulkPreview {
  operationId: string;
  operation: string;
  items: BulkItem[];
  noteCount: number;
  fingerprint: string;
  repairs?: NoteTextPreview[] | null;
}
export interface BulkResult {
  operationId: string;
  state: string;
  items: BulkItem[];
  noteCount: number;
}
export interface RecoverableNote {
  id: string;
  path: string;
  title: string;
  sourceCommit: string;
  deletionCommit: string;
  deletedAt: string;
}
export interface RecoveryPage {
  notes: RecoverableNote[];
  bounded: boolean;
}
export interface GraphNode {
  id: string;
  title: string;
  path: string;
  type: string | null;
  status: string | null;
  depth: number;
}
export interface GraphEdge {
  source: string;
  target: string;
}
export interface KnowledgeGraph {
  focus: string;
  nodes: GraphNode[];
  edges: GraphEdge[];
  limited: boolean;
}
export interface RelatedNote {
  id: string;
  title: string;
  path: string;
  score: number;
  reasons: string[];
}
export interface RediscoveryHit {
  id: string;
  path: string;
  title: string;
  reason: string;
  date: string | null;
}
export interface RediscoveryPage {
  view: string;
  page: number;
  total: number;
  results: RediscoveryHit[];
}
export interface AssetListing {
  metadata: Asset & { createdAt: string; sha256: string };
  referenceCount: number;
}
export interface AssetPage {
  page: number;
  total: number;
  totalBytes: number;
  results: AssetListing[];
}
export interface AssetReference {
  noteId: string;
  title: string;
  path: string;
}
export interface AssetReferencePage {
  page: number;
  total: number;
  results: AssetReference[];
}
export interface AssetDerivedText {
  assetId: string;
  sha256: string;
  kind: string;
  state: string;
  text: string;
  updatedAt: string;
  error?: string | null;
  jobId?: string | null;
}
export type CommentAuthorKind = "user" | "agent";
export interface CommentAuthor { kind: CommentAuthorKind; name: string }
/** A W3C Web Annotation style text-quote anchor captured from rendered reading text, or the whole page. */
export interface CommentAnchor { kind: "page" | "text"; exact?: string | null; prefix?: string | null; suffix?: string | null }
export interface CommentLinkedNote { noteId: string; title?: string | null; path?: string | null }
export interface NoteComment {
  id: string;
  author: CommentAuthor;
  body: string;
  createdAt: string;
  linkedNote?: CommentLinkedNote | null;
}
export interface CommentThread {
  id: string;
  anchor: CommentAnchor;
  status: "open" | "resolved";
  createdAt: string;
  updatedAt: string;
  resolvedAt?: string | null;
  comments: NoteComment[];
  anchorState: "page" | "anchored" | "detached";
  line?: number | null;
  context?: string | null;
  awaitingReply: boolean;
  /** Hidden by the owner. Resolving never hides a thread. */
  hidden?: boolean;
}
export interface NoteComments { noteId: string; title: string; path: string; revision: string; threads: CommentThread[] }
export interface CommentInboxItem { noteId: string; noteTitle: string; notePath: string; thread: CommentThread }
export interface CommentInboxPage { items: CommentInboxItem[]; total: number; nextPage: number | null }
export interface NotificationActor { kind: "user" | "agent" | "device"; name: string; deviceId?: string | null }
export interface NotificationNoteRef { noteId: string; title: string; path: string }
export interface SlateNotification {
  id: string;
  kind: "comment" | "notes";
  createdAt: string;
  updatedAt: string;
  readAt?: string | null;
  actor: NotificationActor;
  comment?: {
    noteId: string;
    noteTitle: string;
    notePath: string;
    threadId: string;
    commentId: string;
    anchorKind: "page" | "text";
    quote?: string | null;
    excerpt: string;
    isReply: boolean;
    linkedNote?: CommentLinkedNote | null;
  } | null;
  notes?: { source: string; count: number; notes: NotificationNoteRef[] } | null;
}
export interface NotificationItem { notification: SlateNotification; fromThisDevice: boolean; unread: boolean }
export interface NotificationPage { items: NotificationItem[]; unread: number; total: number; nextPage: number | null }
/** A link opens one note (noteId) or one folder (folder, a library path), whose notes are read live. */
export interface NoteShare {
  id: string;
  noteId?: string | null;
  folder?: string | null;
  includeSubfolders?: boolean;
  label?: string | null;
  createdAt: string;
  expiresAt?: string | null;
  opens: number;
  lastOpenedAt?: string | null;
}
/** The link's address is only ever returned here, once; Slate keeps just a hash of it. */
export interface CreatedNoteShare { share: NoteShare; url: string }
export interface NoteShareListing { share: NoteShare; title: string; path: string }
/** In a folder link, links names the note's links to other notes the same link opens. */
export interface SharedNoteView {
  kind?: "note";
  title: string;
  markdown: string;
  expiresAt?: string | null;
  links?: SharedNoteLink[] | null;
  folder?: { title: string } | null;
}
export interface SharedNoteLink { raw: string; target: string; heading?: string | null; noteId: string; kind?: string }
/** A folder link's page: its notes' titles, with the subfolder each sits in ("" at the top). */
export interface SharedFolderView {
  kind: "folder";
  title: string;
  notes: { id: string; title: string; folder: string }[];
  expiresAt?: string | null;
}

/** The library database and its checked copy of the library (docs/STORAGE.md, phase 2). */
export interface DatabaseStatus {
  state: "NotConfigured" | "Starting" | "Ready" | "Unavailable" | "Incompatible" | string;
  schemaVersion: number;
  latestSchemaVersion: number;
  migratedAt?: string | null;
  detail?: string | null;
  mirror?: {
    state: "Off" | "Waiting" | "Syncing" | "InSync" | "Different" | "Failed" | string;
    syncedAt?: string | null;
    comparison?: { checkedAt: string; items: number; folders: number; missing: number; extra: number; different: number } | null;
    detail?: string | null;
  } | null;
  /** Which store serves the library, and while the database serves, the last check that the files match it. */
  store?: {
    serving: "files" | "database" | string;
    detail?: string | null;
    notes?: { checked: number; rewritten: number; failed: number; extra: string[] } | null;
    comments?: { checked: number; rewritten: number; failed: number; extra: string[] } | null;
    checkedAt?: string | null;
  } | null;
}
