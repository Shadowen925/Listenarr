<template>
  <Modal :visible="true" size="lg" @close="emit('close')">
    <template #header>
      <ModalHeader title="Search history" @close="emit('close')">
        <template #subtitle>{{ book.title }}</template>
      </ModalHeader>
    </template>
    <ModalBody>
      <p v-if="loading" role="status">Loading search history...</p>
      <p v-else-if="failed" role="alert">
        Search history is unavailable. <button class="btn" @click="load">Try again</button>
      </p>
      <p v-else-if="!checks.length">No saved checks for this book.</p>
      <details v-for="(check, i) in checks" :key="check.id" :open="i === 0" class="check">
        <summary>
          {{ date(check.searchTimestamp) }} &middot; {{ check.searchTrigger }} &middot;
          {{ explain(check.finalOutcome) }}
        </summary>
        <p v-if="i === 0 && check.nextRetryAt">Retry due {{ date(check.nextRetryAt) }}</p>
        <div class="totals">
          <span>{{ check.resultsReturned }} raw results</span>
          <span v-if="check.distinctCandidateCount != null"
            >{{ check.distinctCandidateCount }} distinct</span
          >
          <span v-if="check.identityMatchCount != null"
            >{{ check.identityMatchCount }} identity matches</span
          >
          <span v-if="check.qualityRejectedCount"
            >{{ check.qualityRejectedCount }} rejected by quality profile</span
          >
        </div>
        <p v-if="check.rejectionReasons.length">
          {{ check.rejectionReasons.map(explain).join(' / ') }}
        </p>
        <section v-if="check.submissionAttempts.length">
          <h3>Download attempts</h3>
          <div v-for="(attempt, j) in check.submissionAttempts" :key="j" class="row">
            <strong>{{ attempt.releaseTitle }}</strong>
            <span
              >{{ attempt.clientType }} {{ explain(attempt.outcome) }}
              {{ explain(attempt.failureReason) }}</span
            >
          </div>
        </section>
        <section v-if="check.sources.length">
          <h3>Indexers</h3>
          <div v-for="source in check.sources" :key="source.name" class="row">
            <strong>{{ source.name }}</strong>
            <span>{{ source.count }} results across {{ source.queries }} queries</span>
            <span v-if="source.failures.size" class="issue">{{
              [...source.failures].join(' / ')
            }}</span>
          </div>
        </section>
        <section v-if="check.examples.length">
          <h3>Rejected releases &middot; examples</h3>
          <div v-for="(example, j) in check.examples" :key="j" class="row">
            <strong>{{ example.title }}</strong>
            <span
              >{{ example.source }} &middot; {{ example.reasons.map(explain).join(' / ') }}</span
            >
          </div>
        </section>
        <details v-if="check.queriesAttempted?.length">
          <summary>Search terms ({{ check.queriesAttempted.length }})</summary>
          <ul>
            <li v-for="query in check.queriesAttempted" :key="query">{{ query }}</li>
          </ul>
        </details>
      </details>
    </ModalBody>
  </Modal>
</template>

<script setup lang="ts">
import { onMounted, ref } from 'vue'
import { Modal, ModalHeader, ModalBody } from '@/components/feedback'
import { apiService } from '@/services/api'
import type { Audiobook, AutomaticSearchDiagnosticHistoryItem } from '@/types'

const props = defineProps<{ book: Pick<Audiobook, 'id' | 'title'> }>()
const emit = defineEmits<{ close: [] }>()
const loading = ref(true)
const failed = ref(false)
const checks = ref<ReturnType<typeof summarize>[]>([])
const labels = new Map(
  Object.entries({
    PartialIndexerFailure: 'Incomplete coverage',
    NoSuitableReleases: 'No eligible release',
    NoReleases: 'No results',
    PreviouslyRejected: 'Previously rejected or already tracked',
    InsufficientIdentityEvidence: 'Insufficient evidence for this book',
    IdentityMismatch: 'No matching edition',
    UnconfirmedAuthor: 'Author could not be verified',
    ConflictingAuthor: 'Different author',
    ConflictingNarrator: 'Different narrator',
    ConflictingLanguage: 'Different language',
    ConflictingAsin: 'Different ASIN',
    ConflictingSeriesPosition: 'Different volume',
    MultiBookCollection: 'Collection instead of a single book',
    IndexerCoolingDown: 'Waiting before retry',
    UnsupportedIndexerImplementation: 'Unsupported indexer configuration',
    IndexerTimeout: 'Timed out',
  }),
)
function explain(value?: string | null) {
  if (!value) return ''
  return labels.get(value) ?? value.replace(/([a-z])([A-Z])/g, '$1 $2')
}
function date(value: string) {
  return new Date(value).toLocaleString()
}
function summarize(check: AutomaticSearchDiagnosticHistoryItem) {
  const sources = new Map<
    string,
    { name: string; count: number; queries: number; failures: Set<string> }
  >()
  const examples = []
  for (const entry of check.indexerOutcomes ?? []) {
    const name = entry.indexerName
    const source = sources.get(name) ?? { name, count: 0, queries: 0, failures: new Set<string>() }
    source.count += entry.resultsReturned
    source.queries++
    if (entry.failureReason || entry.outcome === 'Failed')
      source.failures.add(explain(entry.failureReason || entry.outcome))
    sources.set(name, source)
    for (const release of entry.rejectedReleases ?? []) examples.push({ ...release, source: name })
  }
  return { ...check, sources: [...sources.values()], examples }
}
async function load() {
  loading.value = true
  failed.value = false
  try {
    checks.value = (await apiService.getAutomaticSearchHistory(props.book.id, 5)).map(summarize)
  } catch {
    failed.value = true
  } finally {
    loading.value = false
  }
}
onMounted(load)
</script>

<style scoped>
.check {
  border-bottom: 1px solid #8885;
  padding: 0.85rem 0;
  overflow-wrap: anywhere;
}
summary {
  cursor: pointer;
  font-weight: 600;
  padding: 0.4rem 0;
}
.totals,
.row {
  display: flex;
  flex-wrap: wrap;
  gap: 0.35rem 1rem;
  padding: 0.5rem 0;
}
.totals span {
  background: #8882;
  border-radius: 0.35rem;
  padding: 0.35rem 0.6rem;
}
.row {
  border-top: 1px solid #8883;
  font-size: 0.9rem;
}
.row strong {
  flex: 1 1 45%;
}
.issue {
  color: var(--warning-color, #e99c32);
}
h3 {
  margin: 1rem 0 0.4rem;
  font-size: 1rem;
}
</style>
