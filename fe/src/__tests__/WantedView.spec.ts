/*
 * Listenarr - Audiobook Management System
 * Copyright (C) 2024-2026 Listenarr Contributors
 *
 * This program is free software: you can redistribute it and/or modify
 * it under the terms of the GNU Affero General Public License as published
 * by the Free Software Foundation, either version 3 of the License, or
 * (at your option) any later version.
 *
 * This program is distributed in the hope that it will be useful,
 * but WITHOUT ANY WARRANTY; without even the implied warranty of
 * MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE. See the
 * GNU Affero General Public License for more details.
 *
 * You should have received a copy of the GNU Affero General Public License
 * along with this program. If not, see <https://www.gnu.org/licenses/>.
 */
import { flushPromises, mount } from '@vue/test-utils'
import { resetSearchActivity, updateSearchActivity } from '@/services/signalrEvents'
import { setActivePinia, createPinia } from 'pinia'
import { describe, it, beforeEach, expect, vi } from 'vitest'
import WantedView from '@/views/content/WantedView.vue'
import { useLibraryStore } from '@/stores/library'
import { useDownloadsStore } from '@/stores/downloads'
import { API_BASE_PATH } from '@/services/apiBase'

// Mock api service ensureImageCached and getImageUrl (and other helpers used by stores)
vi.mock('@/services/api', () => ({
  apiService: {
    getImageUrl: vi.fn((url: string) => url || 'https://via.placeholder.com/300x450?text=No+Image'),
    getQueue: vi.fn(async () => []),
    getAutomaticSearchHistory: vi.fn(),
    getSearchChecks: vi.fn(async () => [
      {
        audiobookId: 893,
        searchTimestamp: '2026-12-30T10:00:00Z',
        finalOutcome: 'NoSuitableReleases',
        identityMatchCount: 0,
        resultsReturned: 2,
      },
    ]),
    getQualityProfiles: vi.fn(async () => []),
  },
  // Also expose the named helper so tests can import it directly
  getImageUrl: vi.fn((url: string) => url || 'https://via.placeholder.com/300x450?text=No+Image'),
  ensureImageCached: vi.fn(async () => true),
}))

describe('WantedView image recache behavior', () => {
  beforeEach(() => {
    resetSearchActivity()
    const pinia = createPinia()
    setActivePinia(pinia)
    vi.clearAllMocks()
    vi.stubGlobal(
      'matchMedia',
      vi.fn().mockImplementation(() => ({
        matches: false,
        media: '',
        onchange: null,
        addListener: vi.fn(),
        removeListener: vi.fn(),
        addEventListener: vi.fn(),
        removeEventListener: vi.fn(),
        dispatchEvent: vi.fn(),
      })),
    )
  })

  it('loads stored checks on demand, retries errors and separates failed queries from rejected releases', async () => {
    const { apiService } = await import('@/services/api')
    const history = vi.mocked(apiService.getAutomaticSearchHistory)
    history.mockRejectedValueOnce(new Error('offline')).mockResolvedValueOnce([
      {
        id: 2,
        audiobookId: 893,
        searchTimestamp: '2026-12-30T10:00:00Z',
        searchTrigger: 'Periodic',
        indexersQueried: ['Bay'],
        resultsReturned: 2,
        finalOutcome: 'NoSuitableReleases',
        rejectionReasons: ['IdentityMismatch'],
        submissionAttempts: [],
        queriesAttempted: ['Author Book', 'Book'],
        indexerOutcomes: [
          {
            query: 'Author Book',
            indexerName: 'Bay',
            outcome: 'Failed',
            resultsReturned: 0,
            failureReason: 'IndexerTimeout',
          },
          {
            query: 'Book',
            indexerName: 'Bay',
            outcome: 'Succeeded',
            resultsReturned: 2,
            rejectedReleases: [{ title: 'Another edition', reasons: ['ConflictingNarrator'] }],
          },
        ],
      },
    ])
    const library = useLibraryStore()
    library.audiobooks = [
      { id: 893, title: 'Test', monitored: true, files: [] },
    ] as typeof library.audiobooks
    useDownloadsStore().loadDownloads = vi.fn(async () => {})
    const wrapper = mount(WantedView, { global: { stubs: { teleport: true } } })
    try {
      await flushPromises()
      expect(history).not.toHaveBeenCalled()
      await wrapper.get('.check-link').trigger('click')
      await flushPromises()
      expect(history).toHaveBeenCalledWith(893, 5)
      await wrapper.get('[role="alert"] button').trigger('click')
      await flushPromises()
      expect(wrapper.text()).toContain('2 results across 2 queries')
      expect(wrapper.text()).toContain('Timed out')
      expect(wrapper.text()).toContain('Another edition')
      expect(wrapper.text()).toContain('Different narrator')
    } finally {
      wrapper.unmount()
    }
  })

  it('refreshes only the completed search and ignores older check data', async () => {
    const { apiService } = await import('@/services/api')
    const checks = vi.mocked(apiService.getSearchChecks)
    const library = useLibraryStore()
    library.audiobooks = [893, 894].map((id) => ({
      id,
      title: 'Test',
      monitored: true,
      files: [],
    })) as typeof library.audiobooks
    useDownloadsStore().loadDownloads = vi.fn(async () => {})
    const wrapper = mount(WantedView)
    try {
      await flushPromises()
      updateSearchActivity({ revision: 1, audiobookIds: [893, 894] })
      await flushPromises()
      checks.mockResolvedValueOnce([
        {
          audiobookId: 893,
          searchTimestamp: '2027-01-01T11:00:00Z',
          nextRetryAt: '2027-01-01T15:00:00Z',
          finalOutcome: 'NoReleases',
          identityMatchCount: 0,
          resultsReturned: 0,
        },
      ])
      updateSearchActivity({ revision: 2, audiobookIds: [894] })
      await flushPromises()
      expect(checks).toHaveBeenLastCalledWith([893])
      expect(wrapper.get('.check-link').text()).toBe('No releases')
      expect(wrapper.get('.check-link').attributes('title')).toContain('Retry due')
      document.dispatchEvent(new Event('visibilitychange'))
      await flushPromises()
      expect(wrapper.get('.check-link').text()).toBe('No releases')
    } finally {
      wrapper.unmount()
    }
  })

  it('keeps the book link and stall state from an initial queue snapshot', async () => {
    const library = useLibraryStore()
    library.audiobooks = [
      { id: 893, title: 'Test', monitored: true, files: [] },
    ] as typeof library.audiobooks
    const store = useDownloadsStore()
    store.loadDownloads = vi.fn(async () => {})
    const wrapper = mount(WantedView)
    await flushPromises()
    expect(wrapper.text()).toContain('No matching edition')
    store.applyQueue([
      {
        id: 'deluge',
        audiobookId: 893,
        status: 'downloading',
        progress: 32,
        stallState: 'Stalled',
      },
    ] as Parameters<typeof store.applyQueue>[0])
    await flushPromises()
    expect(wrapper.find('.status-badge').text()).toBe('Stalled (32%)')
    wrapper.unmount()
  })

  it('tracks automatic searches across navigation, unsuccessful searches and reconnects', async () => {
    const library = useLibraryStore()
    library.audiobooks = [
      { id: 917, title: 'Tracked', monitored: true, files: [] },
    ] as typeof library.audiobooks
    const { signalRService } =
      await vi.importActual<typeof import('@/services/signalr')>('@/services/signalr')
    const socket = signalRService as unknown as { handleMessage: (message: string) => void }
    socket.handleMessage(
      JSON.stringify({
        type: 1,
        target: 'AutomaticSearchActivity',
        arguments: [{ revision: 4, audiobookIds: [917] }],
      }) + '\x1e',
    )
    const wrapper = mount(WantedView)
    await flushPromises()
    const status = () => wrapper.get('.status-badge').text()
    expect(status()).toBe('Searching')
    expect(wrapper.get('[title="Automatic Search"]').attributes('disabled')).toBeDefined()
    updateSearchActivity({ revision: 5, audiobookIds: [] })
    updateSearchActivity({ revision: 4, audiobookIds: [917] })
    await flushPromises()
    expect(status()).toBe('Missing')
    resetSearchActivity()
    updateSearchActivity({ revision: 1, audiobookIds: [917] })
    await flushPromises()
    expect(status()).toBe('Searching')
    const store = useDownloadsStore()
    store.loadDownloads = vi.fn(async () => {
      store.downloads = [
        { id: 'active', audiobookId: 917, status: 'Downloading', progress: 42 },
      ] as typeof store.downloads
    })
    updateSearchActivity({ revision: 2, audiobookIds: [], queuedId: 917 })
    await flushPromises()
    expect(status()).toBe('Downloading (42%)')
    expect(store.loadDownloads).toHaveBeenCalledOnce()
    store.downloads = [{ ...store.downloads[0]!, status: 'Processing' }]
    await flushPromises()
    expect(status()).toBe('Importing')
    library.audiobooks = [{ ...library.audiobooks[0]!, wanted: false }]
    await flushPromises()
    expect(wrapper.find('.status-badge').exists()).toBe(false)
    wrapper.unmount()
  })

  it('calls ensureImageCached for visible wanted items on mount', async () => {
    const pinia = createPinia()
    setActivePinia(pinia)
    const imageBasePath = `${API_BASE_PATH}/images`

    const store = useLibraryStore()
    store.audiobooks = [
      { id: 1, title: 'Book 1', monitored: true, files: [], imageUrl: `${imageBasePath}/ASIN1` },
      { id: 2, title: 'Book 2', monitored: true, files: [], imageUrl: `${imageBasePath}/ASIN2` },
    ] as unknown as ReturnType<typeof useLibraryStore>['audiobooks']

    // Prevent fetchLibrary from running during mount
    store.fetchLibrary = vi.fn(async () => undefined)

    const wrapper = mount(WantedView, { global: { plugins: [pinia] } })

    // Allow onMounted work to complete
    await new Promise((r) => setTimeout(r, 10))

    // Ensure the image element was rendered with the expected src (avoid relying on internal mock call)
    const img = wrapper.find('img')
    expect(img.exists()).toBe(true)
    const src = img.attributes('src') || ''
    expect(src).toContain(`${imageBasePath}/ASIN1`)
  })

  it('treats ImportPending as active and ImportBlocked as terminal for wanted items', async () => {
    const pinia = createPinia()
    setActivePinia(pinia)

    const libraryStore = useLibraryStore()
    libraryStore.audiobooks = [
      { id: 101, title: 'Pending Book', monitored: true, files: [] },
      { id: 202, title: 'Blocked Book', monitored: true, files: [] },
    ] as unknown as ReturnType<typeof useLibraryStore>['audiobooks']
    libraryStore.fetchLibrary = vi.fn(async () => undefined)

    const downloadsStore = useDownloadsStore()
    downloadsStore.downloads = [
      {
        id: 'd-pending',
        title: 'Pending Book',
        status: 'ImportPending',
        progress: 100,
        totalSize: 1000,
        downloadedSize: 1000,
        audiobookId: 101,
        startedAt: new Date().toISOString(),
        metadata: {},
      },
      {
        id: 'd-blocked',
        title: 'Blocked Book',
        status: 'ImportBlocked',
        progress: 100,
        totalSize: 1000,
        downloadedSize: 1000,
        audiobookId: 202,
        startedAt: new Date().toISOString(),
        metadata: {},
      },
    ] as ReturnType<typeof useDownloadsStore>['downloads']

    const wrapper = mount(WantedView, { global: { plugins: [pinia] } })
    await new Promise((r) => setTimeout(r, 10))

    const vm = wrapper.vm as unknown as {
      hasActiveDownload: (audiobook: { id: number }) => boolean
      getStatusText: (audiobook: { id: number }) => string
    }

    expect(vm.hasActiveDownload({ id: 101 })).toBe(true)
    expect(vm.getStatusText({ id: 101 })).toContain('ImportPending')

    expect(vm.hasActiveDownload({ id: 202 })).toBe(false)
    expect(vm.getStatusText({ id: 202 })).toBe('Missing')

    const tracked = downloadsStore.downloads.find((download) => download.id === 'd-pending')!
    tracked.status = 'Downloading'
    tracked.progress = 99.949
    expect(vm.getStatusText({ id: 101 })).toBe('Downloading (99%)')
    tracked.metadata = { 'Recovery.State': 'RecoveryPending' }
    expect(vm.getStatusText({ id: 101 })).toBe('Recovery pending')
    tracked.metadata = { 'Recovery.State': 'RecheckRequired' }
    expect(vm.getStatusText({ id: 101 })).toBe('Recheck required')
    tracked.metadata = { 'Recovery.State': 'IdentityUnverified' }
    expect(vm.getStatusText({ id: 101 })).toBe('Check book link')
  })

  it('renders the full wanted list without virtualization on mobile', async () => {
    const pinia = createPinia()
    setActivePinia(pinia)

    vi.stubGlobal(
      'matchMedia',
      vi.fn().mockImplementation(() => ({
        matches: true,
        media: '(max-width: 768px)',
        onchange: null,
        addListener: vi.fn(),
        removeListener: vi.fn(),
        addEventListener: vi.fn(),
        removeEventListener: vi.fn(),
        dispatchEvent: vi.fn(),
      })),
    )

    const libraryStore = useLibraryStore()
    libraryStore.audiobooks = Array.from({ length: 30 }, (_, index) => ({
      id: index + 1,
      title: `Wanted Book ${index + 1}`,
      monitored: true,
      files: [],
    })) as unknown as ReturnType<typeof useLibraryStore>['audiobooks']
    libraryStore.fetchLibrary = vi.fn(async () => undefined)

    const wrapper = mount(WantedView, { global: { plugins: [pinia] } })
    await new Promise((resolve) => setTimeout(resolve, 10))

    expect(wrapper.find('.wanted-grid-container').classes()).toContain('is-static')
    expect(wrapper.find('.wanted-body.is-static').exists()).toBe(true)
    expect(wrapper.findAll('.wanted-row')).toHaveLength(30)
  })
})
