<template>
  <section class="tab-content abs-import">
    <div class="form-section">
      <h2>Audiobookshelf connection</h2>
      <p>Import existing records in place. Audiobookshelf metadata is treated as authoritative.</p>

      <div class="connection-fields">
        <label>
          Server URL
          <input
            v-model.trim="connection.url"
            type="url"
            placeholder="http://audiobookshelf:13378"
            autocomplete="url"
          />
        </label>
        <label>
          API key
          <input
            v-model="connection.apiKey"
            type="password"
            autocomplete="new-password"
            :placeholder="connection.hasSavedApiKey ? 'Saved key is protected' : 'API key'"
          />
        </label>
        <div class="actions">
          <button class="btn btn-primary" :disabled="saving" @click="saveConnection">
            {{ saving ? 'Saving…' : 'Save connection' }}
          </button>
          <button
            class="btn btn-secondary"
            :disabled="testing || !connection.hasSavedApiKey"
            @click="testConnection"
          >
            {{ testing ? 'Testing…' : 'Test connection' }}
          </button>
          <button
            class="btn btn-secondary"
            :disabled="loadingLibraries || !connection.hasSavedApiKey"
            @click="loadLibraries"
          >
            {{ loadingLibraries ? 'Loading…' : 'Discover libraries' }}
          </button>
        </div>
      </div>
      <p v-if="connection.hasSavedApiKey" class="muted">
        An API key is saved; it is never returned to the browser.
      </p>
    </div>

    <div v-if="libraries.length > 0" class="form-section">
      <h2>Map libraries to Listenarr root folders</h2>
      <p>Each Audiobookshelf library can map to only one Listenarr root folder.</p>
      <div v-for="root in rootFolders" :key="root.id" class="mapping-row">
        <strong>{{ root.name }}</strong>
        <select
          v-model="mappingDrafts[root.id]"
          :disabled="mappingRootId === root.id"
          :aria-label="`Audiobookshelf library for ${root.name}`"
          @change="saveMapping(root)"
        >
          <option value="">Not mapped</option>
          <option v-for="library in libraries" :key="library.id" :value="library.id">
            {{ library.name }}
          </option>
        </select>
        <span v-if="mappingRootId === root.id" class="muted">Saving…</span>
      </div>
      <p v-if="rootFolders.length === 0" class="muted">
        Add a Listenarr root folder before importing.
      </p>
    </div>

    <div v-if="libraries.length > 0" class="form-section">
      <h2>Import preview</h2>
      <div class="actions">
        <label>
          Audiobookshelf library
          <select v-model="selectedLibraryId">
            <option value="">Select a library</option>
            <option v-for="library in libraries" :key="library.id" :value="library.id">
              {{ library.name }}
            </option>
          </select>
        </label>
        <button
          class="btn btn-secondary"
          :disabled="!selectedLibraryId || previewing"
          @click="loadPreview"
        >
          {{ previewing ? 'Building preview…' : 'Preview import' }}
        </button>
        <button
          class="btn btn-secondary"
          :disabled="!selectedLibraryId || scanning"
          @click="scanLibrary"
        >
          {{ scanning ? 'Requesting scan…' : 'Scan Audiobookshelf library' }}
        </button>
      </div>

      <div v-if="preview" class="preview-summary" aria-live="polite">
        <span>Matched: {{ matchedCount }}</span>
        <span>Unmatched: {{ unmatchedCount }}</span>
        <span>Duplicates: {{ duplicateCount }}</span>
        <span v-if="sharedAudioCount">Records sharing audio files: {{ sharedAudioCount }}</span>
        <span>Missing ASIN/ISBN: {{ missingIdentifierCount }}</span>
      </div>

      <div v-if="preview" class="selection-toolbar" role="toolbar" aria-label="Import selection">
        <strong class="selected-count" data-testid="selected-count"
          >{{ selectedItemIds.size }} selected</strong
        >
        <button
          class="btn btn-primary"
          data-testid="import-selected"
          :disabled="selectedItemIds.size === 0 || importing"
          @click="importSelected"
        >
          {{ importing ? 'Importing…' : `Import ${selectedItemIds.size} selected` }}
        </button>
        <button
          class="btn btn-secondary"
          data-testid="select-all-matched"
          :disabled="matchedCount === 0"
          @click="selectAllMatched"
        >
          Select All Matched ({{ matchedCount }})
        </button>
        <button
          class="btn btn-secondary"
          data-testid="select-visible-matched"
          :disabled="visibleMatchedCount === 0"
          @click="selectVisibleMatched"
        >
          Select Visible Matched ({{ visibleMatchedCount }})
        </button>
        <button
          class="btn btn-secondary"
          data-testid="clear-selection"
          :disabled="selectedItemIds.size === 0"
          @click="clearSelection"
        >
          Clear selection
        </button>
      </div>

      <div v-if="preview" class="actions">
        <label>
          Search
          <input v-model.trim="searchText" type="search" placeholder="Title, author or path" />
        </label>
        <label>
          Status
          <select v-model="statusFilter" data-testid="import-status-filter">
            <option value="All">All</option>
            <option value="Matched">Matched</option>
            <option value="Unmatched">Unmatched</option>
            <option value="SharedAudio">Shared audio files</option>
            <option value="Duplicate">Duplicate</option>
            <option value="MissingIdentifiers">Missing ASIN/ISBN</option>
          </select>
        </label>
        <label class="inline-check">
          <input v-model="exportFilteredOnly" type="checkbox" />
          Export filtered only
        </label>
        <button
          class="btn btn-secondary"
          data-testid="export-unmatched"
          :disabled="exportUnmatchedCount === 0"
          @click="exportUnmatched"
        >
          Export Unmatched ({{ exportUnmatchedCount }})
        </button>
        <button class="btn btn-secondary" data-testid="export-full" @click="exportFullPreview">
          Export Full Preview
        </button>
      </div>

      <div v-if="preview?.items.length" class="preview-table-wrap">
        <table class="preview-table">
          <thead>
            <tr>
              <th scope="col">Import</th>
              <th scope="col">Title</th>
              <th scope="col">Author</th>
              <th scope="col">Status</th>
              <th scope="col">Listenarr path</th>
              <th scope="col">Identifiers</th>
            </tr>
          </thead>
          <tbody>
            <tr v-for="item in pagedItems" :key="item.itemId">
              <td>
                <input
                  v-if="item.status === 'Matched'"
                  type="checkbox"
                  :checked="selectedItemIds.has(item.itemId)"
                  :aria-label="`Import ${item.title}`"
                  @change="toggleSelection(item.itemId)"
                />
              </td>
              <td>{{ item.title }}</td>
              <td>{{ item.author || 'Unknown author' }}</td>
              <td :title="item.reason || undefined">{{ item.status }}</td>
              <td>
                {{ item.listenarrPath || item.reason || '—' }}
                <div v-if="item.failureCategory === 'SharedAudio'">
                  {{ item.reason }} Record ID: {{ item.itemId }}
                </div>
              </td>
              <td>{{ item.missingIdentifiers ? 'Missing ASIN/ISBN' : 'Available' }}</td>
            </tr>
          </tbody>
        </table>
        <div class="actions pager">
          <button class="btn btn-secondary" :disabled="page <= 1" @click="page--">Previous</button>
          <span data-testid="page-info"
            >Page {{ page }} of {{ pageCount }} ({{ filteredItems.length }} books)</span
          >
          <button class="btn btn-secondary" :disabled="page >= pageCount" @click="page++">
            Next
          </button>
        </div>
      </div>

      <div v-if="importResult" class="result-message" role="status">
        <strong>
          Imported {{ importResult.importedCount }}; skipped {{ importResult.skippedCount }}; failed
          {{ importResult.failedCount ?? 0 }}
          <template v-if="importResult.selectedCount !== undefined">
            (of {{ importResult.selectedCount }} selected)
          </template>
        </strong>
        <span v-if="importResult.importedAt" class="muted">
          at {{ importResult.importedAt }} · library {{ importResult.libraryId }}
        </span>
        <ul v-if="importResult.items?.length">
          <li v-for="item in importResult.items" :key="item.itemId">
            {{ item.outcome }} — {{ item.title
            }}<template v-if="item.reason">: {{ item.reason }}</template>
          </li>
        </ul>
        <ul v-else-if="importResult.messages.length">
          <li v-for="message in importResult.messages" :key="message">{{ message }}</li>
        </ul>
        <button class="btn btn-secondary" data-testid="export-results" @click="exportImportResults">
          Export import results
        </button>
      </div>
    </div>

    <div v-if="libraries.length > 0" class="form-section">
      <h2>Synchronize series metadata</h2>
      <p>
        Preview series memberships for audiobooks already imported from Audiobookshelf, then update
        only their series names and positions.
      </p>
      <div class="actions">
        <button
          class="btn btn-secondary"
          data-testid="preview-series-sync"
          :disabled="!selectedLibraryId || seriesSyncPreviewing"
          @click="loadSeriesSyncPreview()"
        >
          {{ seriesSyncPreviewing ? 'Building preview…' : 'Preview series sync' }}
        </button>
        <button
          class="btn btn-primary"
          data-testid="sync-selected-series"
          :disabled="selectedSeriesItemIds.size === 0 || seriesSyncing"
          @click="synchronizeSelectedSeries"
        >
          {{ seriesSyncing ? 'Synchronizing…' : `Update ${selectedSeriesItemIds.size} selected` }}
        </button>
        <button
          class="btn btn-secondary"
          data-testid="select-series-updates"
          :disabled="seriesNeedsUpdateCount === 0"
          @click="selectAllSeriesUpdates"
        >
          Select all needing updates ({{ seriesNeedsUpdateCount }})
        </button>
        <button
          class="btn btn-secondary"
          data-testid="select-visible-series-updates"
          :disabled="visibleSeriesNeedsUpdateCount === 0"
          @click="selectVisibleSeriesUpdates"
        >
          Select visible updates ({{ visibleSeriesNeedsUpdateCount }})
        </button>
        <button
          class="btn btn-secondary"
          :disabled="selectedSeriesItemIds.size === 0"
          @click="selectedSeriesItemIds = new Set()"
        >
          Clear selection
        </button>
        <button
          class="btn btn-secondary"
          data-testid="export-series-csv"
          :disabled="!seriesSyncPreview?.items.length"
          @click="exportSeriesDiagnostics('csv')"
        >
          Export diagnostics CSV
        </button>
        <button
          class="btn btn-secondary"
          data-testid="export-series-json"
          :disabled="!seriesSyncPreview?.items.length"
          @click="exportSeriesDiagnostics('json')"
        >
          Export diagnostics JSON
        </button>
      </div>
      <div v-if="seriesSyncPreview" class="series-sync-filters">
        <label>
          Search books, authors, series, or item IDs
          <input
            v-model="seriesSearchText"
            type="search"
            data-testid="series-sync-search"
            placeholder="Search diagnostics"
          />
        </label>
        <label>
          Status
          <select v-model="seriesStatusFilter" data-testid="series-sync-status-filter">
            <option value="All">All statuses</option>
            <option value="NeedsUpdate">Needs update</option>
            <option value="UpToDate">Up to date</option>
            <option value="NoSeries">No series</option>
            <option value="SourceUnavailable">Source unavailable</option>
            <option value="ParseError">Parse error</option>
            <option value="Conflict">Conflict</option>
            <option value="MissingInAudiobookshelf">Missing in Audiobookshelf</option>
          </select>
        </label>
      </div>
      <div v-if="seriesSyncPreview" class="preview-summary" aria-live="polite">
        <span>Needs update: {{ seriesNeedsUpdateCount }}</span>
        <span>Up to date: {{ seriesUpToDateCount }}</span>
        <span>No series: {{ seriesNoSeriesCount }}</span>
        <span>Source unavailable: {{ seriesSourceUnavailableCount }}</span>
        <span>Parse errors: {{ seriesParseErrorCount }}</span>
        <span>Conflicts: {{ seriesConflictCount }}</span>
        <span>Missing in Audiobookshelf: {{ seriesMissingCount }}</span>
      </div>
      <div v-if="seriesSyncPreview?.items.length" class="preview-table-wrap">
        <table class="preview-table">
          <thead>
            <tr>
              <th scope="col">Update</th>
              <th scope="col">Title</th>
              <th scope="col">Author</th>
              <th scope="col">Status</th>
              <th scope="col">Listenarr series</th>
              <th scope="col">Source series</th>
              <th scope="col">Proposed series</th>
              <th scope="col">Diagnostics</th>
            </tr>
          </thead>
          <tbody>
            <tr v-for="item in filteredSeriesSyncItems" :key="item.itemId">
              <td>
                <input
                  v-if="item.status === 'NeedsUpdate'"
                  type="checkbox"
                  :checked="selectedSeriesItemIds.has(item.itemId)"
                  :aria-label="`Update series for ${item.title}`"
                  @change="toggleSeriesSelection(item.itemId)"
                />
              </td>
              <td>{{ item.title }}</td>
              <td>{{ item.author || '—' }}</td>
              <td>{{ item.status }}</td>
              <td>{{ formatSeries(item.currentSeries) }}</td>
              <td>{{ formatSeries(item.audiobookshelfSeries) }}</td>
              <td>{{ formatSeries(item.proposedSeries ?? item.audiobookshelfSeries) }}</td>
              <td class="series-sync-diagnostics">
                <span>
                  Source {{ item.sourceSeriesCount ?? item.audiobookshelfSeries.length }}; parsed
                  {{ item.parsedSeriesCount ?? item.audiobookshelfSeries.length }}; current
                  {{ item.listenarrSeriesCount ?? item.currentSeries.length }}
                </span>
                <span v-if="item.failureReason">{{ item.failureReason }}</span>
                <button
                  v-if="item.status === 'NeedsUpdate'"
                  type="button"
                  class="btn btn-small btn-secondary"
                  :disabled="seriesSyncing"
                  :data-testid="`sync-series-${item.itemId}`"
                  @click="synchronizeOneSeries(item.itemId, item.title)"
                >
                  Update this book
                </button>
              </td>
            </tr>
            <tr v-if="filteredSeriesSyncItems.length === 0">
              <td colspan="8">No series diagnostics match the current filters.</td>
            </tr>
          </tbody>
        </table>
      </div>
      <div v-if="seriesSyncResult" class="result-message" role="status">
        <strong>
          Updated {{ seriesSyncResult.updatedCount }}; skipped {{ seriesSyncResult.skippedCount }};
          failed {{ seriesSyncResult.failedCount }}
        </strong>
        <ul v-if="seriesSyncResult.items.length">
          <li v-for="item in seriesSyncResult.items" :key="item.itemId">
            {{ item.outcome }} — {{ item.title
            }}<template v-if="item.reason">: {{ item.reason }}</template>
          </li>
        </ul>
      </div>
    </div>
    <p v-if="error" class="error-message" role="alert">{{ error }}</p>
    <p v-if="notice" class="success-message" role="status">{{ notice }}</p>
  </section>
</template>

<script setup lang="ts">
import { computed, onMounted, reactive, ref, watch } from 'vue'
import { apiService } from '@/services/api'
import {
  buildFullPreviewCsv,
  buildImportResultCsv,
  buildSeriesSyncCsv,
  buildUnmatchedCsv,
  downloadCsv,
  downloadJson,
  exportFileName,
} from '@/utils/audiobookshelfImport'
import { useLibraryStore } from '@/stores/library'
import type {
  AudiobookshelfImportConnectionSettings,
  AudiobookshelfImportPreview,
  AudiobookshelfImportResult,
  AudiobookshelfLibrary,
  AudiobookSeriesMembershipPreview,
  AudiobookshelfSeriesSyncPreview,
  AudiobookshelfSeriesSyncResult,
  RootFolder,
} from '@/types'

const connection = reactive<AudiobookshelfImportConnectionSettings>({
  url: '',
  apiKey: '',
  hasSavedApiKey: false,
})
const libraryStore = useLibraryStore()
const libraries = ref<AudiobookshelfLibrary[]>([])
const rootFolders = ref<RootFolder[]>([])
const mappingDrafts = reactive<Record<number, string>>({})
const selectedLibraryId = ref('')
const preview = ref<AudiobookshelfImportPreview | null>(null)
const selectedItemIds = ref(new Set<string>())
const importResult = ref<AudiobookshelfImportResult | null>(null)
const seriesSyncPreview = ref<AudiobookshelfSeriesSyncPreview | null>(null)
const selectedSeriesItemIds = ref(new Set<string>())
const seriesSyncResult = ref<AudiobookshelfSeriesSyncResult | null>(null)
const seriesSearchText = ref('')
const seriesStatusFilter = ref('All')
const searchText = ref('')
const statusFilter = ref('All')
const exportFilteredOnly = ref(false)
const page = ref(1)
const PAGE_SIZE = 50
const saving = ref(false)
const testing = ref(false)
const loadingLibraries = ref(false)
const mappingRootId = ref<number | null>(null)
const previewing = ref(false)
const importing = ref(false)
const scanning = ref(false)
const seriesSyncPreviewing = ref(false)
const seriesSyncing = ref(false)
const error = ref('')
const notice = ref('')

const matchedCount = computed(
  () => preview.value?.items.filter((item) => item.status === 'Matched').length ?? 0,
)
const unmatchedCount = computed(
  () => preview.value?.items.filter((item) => item.status === 'Unmatched').length ?? 0,
)
const duplicateCount = computed(
  () => preview.value?.items.filter((item) => item.status === 'Duplicate').length ?? 0,
)
const missingIdentifierCount = computed(
  () => preview.value?.items.filter((item) => item.missingIdentifiers).length ?? 0,
)
const seriesNeedsUpdateCount = computed(
  () =>
    seriesSyncPreview.value?.summary?.needsUpdate ??
    seriesSyncPreview.value?.items.filter((item) => item.status === 'NeedsUpdate').length ??
    0,
)
const seriesUpToDateCount = computed(
  () =>
    seriesSyncPreview.value?.summary?.upToDate ??
    seriesSyncPreview.value?.items.filter((item) => item.status === 'UpToDate').length ??
    0,
)
const seriesNoSeriesCount = computed(
  () =>
    seriesSyncPreview.value?.summary?.noSeries ??
    seriesSyncPreview.value?.items.filter((item) => item.status === 'NoSeries').length ??
    0,
)
const seriesSourceUnavailableCount = computed(
  () =>
    seriesSyncPreview.value?.summary?.sourceUnavailable ??
    seriesSyncPreview.value?.items.filter((item) => item.status === 'SourceUnavailable').length ??
    0,
)
const seriesParseErrorCount = computed(
  () =>
    seriesSyncPreview.value?.summary?.parseError ??
    seriesSyncPreview.value?.items.filter((item) => item.status === 'ParseError').length ??
    0,
)
const seriesConflictCount = computed(
  () =>
    seriesSyncPreview.value?.summary?.conflict ??
    seriesSyncPreview.value?.items.filter((item) => item.status === 'Conflict').length ??
    0,
)
const seriesMissingCount = computed(
  () =>
    seriesSyncPreview.value?.summary?.missingInAudiobookshelf ??
    seriesSyncPreview.value?.items.filter((item) => item.status === 'MissingInAudiobookshelf')
      .length ??
    0,
)
const filteredSeriesSyncItems = computed(() => {
  const needle = seriesSearchText.value.trim().toLocaleLowerCase()
  return (seriesSyncPreview.value?.items ?? []).filter((item) => {
    if (seriesStatusFilter.value !== 'All' && item.status !== seriesStatusFilter.value) {
      return false
    }
    if (!needle) return true
    const values = [
      item.itemId,
      item.title,
      item.author,
      ...item.currentSeries.map((series) => series.name),
      ...item.audiobookshelfSeries.map((series) => series.name),
      ...(item.proposedSeries ?? []).map((series) => series.name),
    ]
    return values.some((value) => value?.toLocaleLowerCase().includes(needle))
  })
})
const visibleSeriesNeedsUpdateCount = computed(
  () => filteredSeriesSyncItems.value.filter((item) => item.status === 'NeedsUpdate').length,
)

const sharedAudioCount = computed(
  () => preview.value?.items.filter((item) => item.failureCategory === 'SharedAudio').length ?? 0,
)
const filteredItems = computed(() => {
  const needle = searchText.value.toLowerCase()
  return (preview.value?.items ?? []).filter((item) => {
    if (statusFilter.value === 'SharedAudio') {
      if (item.failureCategory !== 'SharedAudio') return false
    } else if (statusFilter.value === 'MissingIdentifiers') {
      if (!item.missingIdentifiers) return false
    } else if (statusFilter.value !== 'All' && item.status !== statusFilter.value) {
      return false
    }
    if (!needle) return true
    return [item.title, item.author, item.audiobookshelfPath, item.listenarrPath, item.itemId]
      .filter(Boolean)
      .some((value) => String(value).toLowerCase().includes(needle))
  })
})
const pageCount = computed(() => Math.max(1, Math.ceil(filteredItems.value.length / PAGE_SIZE)))
const pagedItems = computed(() =>
  filteredItems.value.slice((page.value - 1) * PAGE_SIZE, page.value * PAGE_SIZE),
)
const visibleMatchedCount = computed(
  () => pagedItems.value.filter((item) => item.status === 'Matched').length,
)
const exportUnmatchedCount = computed(() => {
  const source = exportFilteredOnly.value ? filteredItems.value : (preview.value?.items ?? [])
  return source.filter((item) => item.status === 'Unmatched').length
})

// Filters change what is listed, never what is selected.
watch([searchText, statusFilter], () => {
  page.value = 1
})
watch(selectedLibraryId, () => {
  seriesSyncPreview.value = null
  selectedSeriesItemIds.value = new Set()
  seriesSyncResult.value = null
})
function errorMessage(reason: unknown): string {
  return reason instanceof Error ? reason.message : 'Audiobookshelf request failed.'
}

async function loadInitialState() {
  error.value = ''
  try {
    const [settings, roots] = await Promise.all([
      apiService.getAudiobookshelfImportSettings(),
      apiService.getRootFolders(),
    ])
    connection.url = settings.url
    connection.hasSavedApiKey = settings.hasSavedApiKey
    rootFolders.value = roots
    for (const root of roots) {
      mappingDrafts[root.id] = root.audiobookshelfLibraryId ?? ''
    }
  } catch (reason) {
    error.value = errorMessage(reason)
  }
}

async function saveConnection() {
  saving.value = true
  error.value = ''
  notice.value = ''
  try {
    const saved = await apiService.saveAudiobookshelfImportSettings({
      url: connection.url,
      apiKey: connection.apiKey || null,
      hasSavedApiKey: connection.hasSavedApiKey,
    })
    connection.url = saved.url
    connection.hasSavedApiKey = saved.hasSavedApiKey
    connection.apiKey = ''
    notice.value = 'Audiobookshelf connection settings saved.'
  } catch (reason) {
    error.value = errorMessage(reason)
  } finally {
    saving.value = false
  }
}

async function testConnection() {
  testing.value = true
  error.value = ''
  notice.value = ''
  try {
    const result = await apiService.testAudiobookshelfConnection()
    notice.value = result.message
  } catch (reason) {
    error.value = errorMessage(reason)
  } finally {
    testing.value = false
  }
}

async function loadLibraries() {
  loadingLibraries.value = true
  error.value = ''
  try {
    libraries.value = await apiService.getAudiobookshelfLibraries()
  } catch (reason) {
    error.value = errorMessage(reason)
  } finally {
    loadingLibraries.value = false
  }
}

async function saveMapping(root: RootFolder) {
  mappingRootId.value = root.id
  error.value = ''
  try {
    const updated = await apiService.updateRootFolderAudiobookshelfMapping(
      root.id,
      mappingDrafts[root.id] || null,
    )
    rootFolders.value = rootFolders.value.map((entry) => (entry.id === root.id ? updated : entry))
    mappingDrafts[root.id] = updated.audiobookshelfLibraryId ?? ''
  } catch (reason) {
    mappingDrafts[root.id] = root.audiobookshelfLibraryId ?? ''
    error.value = errorMessage(reason)
  } finally {
    mappingRootId.value = null
  }
}

async function loadPreview() {
  if (!selectedLibraryId.value) return
  previewing.value = true
  error.value = ''
  try {
    preview.value = await apiService.previewAudiobookshelfImport(selectedLibraryId.value)
    selectedItemIds.value = new Set()
    page.value = 1
  } catch (reason) {
    error.value = errorMessage(reason)
  } finally {
    previewing.value = false
  }
}

async function loadSeriesSyncPreview(preserveResult = false) {
  if (!selectedLibraryId.value) return
  seriesSyncPreviewing.value = true
  error.value = ''
  if (!preserveResult) seriesSyncResult.value = null
  try {
    seriesSyncPreview.value = await apiService.previewAudiobookshelfSeriesSync(
      selectedLibraryId.value,
    )
    selectedSeriesItemIds.value = new Set()
  } catch (reason) {
    error.value = errorMessage(reason)
  } finally {
    seriesSyncPreviewing.value = false
  }
}

function toggleSeriesSelection(itemId: string) {
  const next = new Set(selectedSeriesItemIds.value)
  if (next.has(itemId)) next.delete(itemId)
  else next.add(itemId)
  selectedSeriesItemIds.value = next
}

function selectAllSeriesUpdates() {
  selectedSeriesItemIds.value = new Set(
    (seriesSyncPreview.value?.items ?? [])
      .filter((item) => item.status === 'NeedsUpdate')
      .map((item) => item.itemId),
  )
}

function selectVisibleSeriesUpdates() {
  const next = new Set(selectedSeriesItemIds.value)
  for (const item of filteredSeriesSyncItems.value) {
    if (item.status === 'NeedsUpdate') next.add(item.itemId)
  }
  selectedSeriesItemIds.value = next
}

function formatSeries(series: AudiobookSeriesMembershipPreview[]) {
  return series.length
    ? series
        .map(
          (membership) =>
            `${membership.name}${membership.position ? ` #${membership.position}` : ''}`,
        )
        .join(', ')
    : '—'
}

function toggleSelection(itemId: string) {
  const next = new Set(selectedItemIds.value)
  if (next.has(itemId)) next.delete(itemId)
  else next.add(itemId)
  selectedItemIds.value = next
}

function selectAllMatched() {
  selectedItemIds.value = new Set(
    (preview.value?.items ?? [])
      .filter((item) => item.status === 'Matched')
      .map((item) => item.itemId),
  )
}

function selectVisibleMatched() {
  const next = new Set(selectedItemIds.value)
  for (const item of pagedItems.value) {
    if (item.status === 'Matched') next.add(item.itemId)
  }
  selectedItemIds.value = next
}

function clearSelection() {
  selectedItemIds.value = new Set()
}

function runExport(kind: 'unmatched' | 'preview' | 'import-results', build: () => string) {
  error.value = ''
  try {
    downloadCsv(exportFileName(kind), build())
  } catch (reason) {
    error.value = `Export failed: ${errorMessage(reason)}`
  }
}

function exportUnmatched() {
  runExport('unmatched', () =>
    buildUnmatchedCsv(
      exportFilteredOnly.value ? filteredItems.value : (preview.value?.items ?? []),
    ),
  )
}

function exportFullPreview() {
  runExport('preview', () =>
    buildFullPreviewCsv(
      exportFilteredOnly.value ? filteredItems.value : (preview.value?.items ?? []),
    ),
  )
}

function exportImportResults() {
  if (importResult.value) {
    const result = importResult.value
    runExport('import-results', () => buildImportResultCsv(result))
  }
}

async function importSelected() {
  const count = selectedItemIds.value.size
  if (!selectedLibraryId.value || count === 0) return
  const noun = count === 1 ? 'audiobook' : 'audiobooks'
  const confirmed = window.confirm(
    `Import ${count} selected ${noun} from Audiobookshelf? Existing files will not be moved, renamed or modified.`,
  )
  if (!confirmed) return
  importing.value = true
  error.value = ''
  try {
    importResult.value = await apiService.importAudiobookshelfItems(selectedLibraryId.value, [
      ...selectedItemIds.value,
    ])
    await loadPreview()
  } catch (reason) {
    error.value = errorMessage(reason)
  } finally {
    importing.value = false
  }
}

async function synchronizeSelectedSeries() {
  const count = selectedSeriesItemIds.value.size
  if (!selectedLibraryId.value || count === 0) return
  const confirmed = window.confirm(
    `Update series metadata for ${count} selected audiobook${count === 1 ? '' : 's'}? No other audiobook metadata or files will be changed.`,
  )
  if (!confirmed) return
  await synchronizeSeries([...selectedSeriesItemIds.value])
}

async function synchronizeOneSeries(itemId: string, title: string) {
  if (!selectedLibraryId.value) return
  if (
    !window.confirm(
      `Update series metadata for "${title}"? No other audiobook metadata or files will be changed.`,
    )
  ) {
    return
  }
  await synchronizeSeries([itemId])
}

async function synchronizeSeries(itemIds: string[]) {
  seriesSyncing.value = true
  error.value = ''
  try {
    seriesSyncResult.value = await apiService.synchronizeAudiobookshelfSeries(
      selectedLibraryId.value,
      itemIds,
    )
    await libraryStore.fetchLibrary()
    await loadSeriesSyncPreview(true)
  } catch (reason) {
    error.value = errorMessage(reason)
  } finally {
    seriesSyncing.value = false
  }
}

function exportSeriesDiagnostics(format: 'csv' | 'json') {
  const items = seriesSyncPreview.value?.items ?? []
  if (format === 'csv') {
    downloadCsv(exportFileName('series-diagnostics'), buildSeriesSyncCsv(items))
    return
  }
  downloadJson(
    exportFileName('series-diagnostics', 'json'),
    JSON.stringify(
      {
        libraryId: seriesSyncPreview.value?.libraryId,
        exportedAt: new Date().toISOString(),
        summary: seriesSyncPreview.value?.summary,
        items,
      },
      null,
      2,
    ),
  )
}

async function scanLibrary() {
  if (!selectedLibraryId.value) return
  scanning.value = true
  error.value = ''
  notice.value = ''
  try {
    await apiService.triggerAudiobookshelfLibraryScan(selectedLibraryId.value)
    notice.value = 'Audiobookshelf library scan requested.'
  } catch (reason) {
    error.value = errorMessage(reason)
  } finally {
    scanning.value = false
  }
}

onMounted(loadInitialState)
</script>

<style scoped>
.abs-import {
  display: grid;
  gap: 1rem;
}

.form-section {
  display: grid;
  gap: 0.75rem;
  padding: 1rem;
  border: 1px solid var(--border-color, #333);
  border-radius: 0.75rem;
}

.form-section h2,
.form-section p {
  margin: 0;
}

.connection-fields {
  display: grid;
  grid-template-columns: repeat(auto-fit, minmax(15rem, 1fr));
  gap: 0.75rem;
}

.connection-fields label,
.actions label {
  display: grid;
  gap: 0.35rem;
}

.connection-fields input,
.mapping-row select,
.actions select {
  min-height: 2.5rem;
  padding: 0.5rem;
}

.actions {
  display: flex;
  flex-wrap: wrap;
  align-items: end;
  gap: 0.5rem;
}

.mapping-row {
  display: grid;
  grid-template-columns: minmax(10rem, 1fr) minmax(15rem, 2fr) auto;
  align-items: center;
  gap: 0.75rem;
}

.preview-summary {
  display: flex;
  flex-wrap: wrap;
  gap: 1rem;
  font-weight: 600;
}

.preview-table-wrap {
  overflow-x: auto;
}

.preview-table {
  width: 100%;
  border-collapse: collapse;
}

.preview-table th,
.preview-table td {
  padding: 0.55rem;
  border-bottom: 1px solid var(--border-color, #333);
  text-align: left;
}

.preview-table td:nth-child(5) {
  max-width: 24rem;
  overflow-wrap: anywhere;
}

.selection-toolbar {
  position: sticky;
  top: 0;
  z-index: 2;
  display: flex;
  flex-wrap: wrap;
  align-items: center;
  gap: 0.5rem;
  padding: 0.5rem;
  background: var(--card-bg, #1e1e1e);
  border: 1px solid var(--border-color, #333);
  border-radius: 0.5rem;
}

.inline-check {
  display: flex !important;
  align-items: center;
  grid-template-columns: none;
}
.muted {
  opacity: 0.75;
}

.error-message {
  color: var(--danger-color, #e66);
}

.success-message {
  color: var(--success-color, #6c6);
}

.result-message {
  overflow-wrap: anywhere;
}

@media (max-width: 640px) {
  .mapping-row {
    grid-template-columns: 1fr;
  }

  .actions {
    align-items: stretch;
  }
}
</style>
