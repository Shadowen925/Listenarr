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
import { describe, it, expect, vi, beforeEach, afterEach } from 'vitest'
import { mount, flushPromises } from '@vue/test-utils'

type ActivityItem = {
  id: string
  title?: string
  status?: string
  downloadClientId?: string
  downloadClient?: string
  downloadClientType?: string
  progress?: number
  canRemove?: boolean
  activityAssociatedDownloadIds?: string[]
  activityOperationIdentity?: string
}

type ActivityViewVm = {
  allActivityItems: ActivityItem[]
  filteredQueue: ActivityItem[]
  filterText: string
  showRemoveModal: boolean
  clientHasQueueEntry: boolean | null
  queueHealthClients: Array<{ name: string; isUnavailable?: boolean }>
  applyQueueSnapshot: (payload: unknown) => void
  removeFromQueue: (item: ActivityItem) => Promise<void> | void
  removeError: string
  confirmRemove: (mode?: string) => Promise<void>
  refreshQueue: () => Promise<void>
}

const mockSignalR = () => {
  vi.doMock('@/services/signalr', () => ({
    signalRService: {
      onQueueUpdate: vi.fn(() => () => undefined),
    },
  }))
}

const mockApi = (overrides: Record<string, unknown> = {}) => {
  const apiService = {
    getQueue: vi.fn(async () => []),
    getRecentHistory: vi.fn(async () => []),
    getActivityDismissals: vi.fn(async () => []),
    getVerifiedImportDownloadIds: vi.fn(async () => []),
    getQuickAddOperations: vi.fn(async () => []),
    retryQuickAddOperation: vi.fn(async () => undefined),
    getAutomaticSearchHistory: vi.fn(async () => []),
    dismissActivityEntries: vi.fn(async () => ({ dismissed: 1 })),
    searchAndDownload: vi.fn(async () => ({ success: true })),
    removeFromQueue: vi.fn(async () => undefined),
    cancelDownload: vi.fn(async () => undefined),
    removeQueueItem: vi.fn(async () => ({ success: true, message: 'ok' })),
    ...overrides,
  }

  vi.doMock('@/services/api', () => ({
    apiService,
  }))

  return apiService
}

const mockConfigurationStore = (showCompletedExternalDownloads = false) => {
  vi.doMock('@/stores/configuration', () => ({
    useConfigurationStore: () => ({
      applicationSettings: { showCompletedExternalDownloads },
      loadApplicationSettings: vi.fn(async () => undefined),
    }),
  }))
}

const mockLibraryStore = (audiobooks: Array<{ id: number; title: string }> = []) => {
  vi.doMock('@/stores/library', () => ({
    useLibraryStore: () => ({
      audiobooks,
    }),
  }))
}

let currentMoveJobsStore: Record<string, unknown>

const mockMoveJobsStore = (overrides: Record<string, unknown> = {}) => {
  currentMoveJobsStore = {
    trackedJobs: [],
    start: vi.fn(),
    ...overrides,
  }

  return currentMoveJobsStore
}

const mockDownloadsStore = (overrides: Record<string, unknown> = {}) => {
  const store = {
    activeDownloads: [],
    completedDownloads: [],
    failedDownloads: [],
    loadDownloads: vi.fn(async () => undefined),
    ...overrides,
  }

  vi.doMock('@/stores/downloads', () => ({
    useDownloadsStore: () => store,
  }))

  return store
}

const mountActivityView = async () => {
  const { default: ActivityViewComponent } = await import('@/views/activity/ActivityView.vue')
  const wrapper = mount(ActivityViewComponent, {
    global: {
      stubs: {
        CustomSelect: true,
        RouterLink: { template: '<a><slot /></a>' },
        ManualImportModal: {
          props: ['isOpen', 'initialPath', 'sourceTitle'],
          template:
            '<div data-testid="manual-import-modal" :data-open="isOpen" :data-path="initialPath" :data-title="sourceTitle" />',
        },
      },
    },
  })

  await flushPromises()
  await new Promise((resolve) => setTimeout(resolve, 0))
  return wrapper
}

describe('ActivityView', () => {
  beforeEach(() => {
    vi.resetModules()
    vi.clearAllMocks()
    mockMoveJobsStore()
    vi.doMock('@/stores/moveJobs', () => ({
      useMoveJobsStore: () => currentMoveJobsStore,
    }))
    vi.spyOn(globalThis, 'setInterval').mockReturnValue(
      1 as unknown as ReturnType<typeof setInterval>,
    )
    vi.spyOn(globalThis, 'clearInterval').mockImplementation(() => undefined)
  })

  afterEach(() => {
    vi.restoreAllMocks()
  })

  it('shows active library move progress in the unified activity list', async () => {
    mockSignalR()
    mockApi()
    mockConfigurationStore(false)
    mockLibraryStore([{ id: 42, title: 'Book' }])
    mockDownloadsStore()
    mockMoveJobsStore({
      trackedJobs: [
        {
          jobId: 'job-1',
          audiobookId: 42,
          status: 'Running',
          progress: 37.5,
          phase: 'Copying',
          target: '/library/book',
        },
      ],
    })

    const wrapper = await mountActivityView()
    const vm = wrapper.vm as unknown as ActivityViewVm
    const move = vm.allActivityItems.find((item) => item.id === 'move:job-1')

    expect(move).toMatchObject({ status: 'moving', progress: 37.5 })
    expect(wrapper.text()).toContain('38%')
    expect(wrapper.text()).toContain('Moving')
  })

  it('includes completed external downloads from the downloads store in the unified list', async () => {
    mockSignalR()
    mockApi()
    mockConfigurationStore(true)
    mockLibraryStore()
    mockDownloadsStore({
      completedDownloads: [
        {
          id: 'd1',
          status: 'Completed',
          progress: 100,
          downloadClientId: 'SABnzbd',
          startedAt: new Date().toISOString(),
          title: 'One',
          downloadedSize: 1000,
          totalSize: 1000,
        },
        {
          id: 'd2',
          status: 'Completed',
          progress: 100,
          downloadClientId: 'qbittorrent',
          startedAt: new Date().toISOString(),
          title: 'Two',
          downloadedSize: 2000,
          totalSize: 2000,
        },
        {
          id: 'd3',
          status: 'Completed',
          progress: 100,
          downloadClientId: 'transmission',
          startedAt: new Date().toISOString(),
          title: 'Three',
          downloadedSize: 3000,
          totalSize: 3000,
        },
        {
          id: 'd4',
          status: 'Completed',
          progress: 100,
          downloadClientId: 'nzbget',
          startedAt: new Date().toISOString(),
          title: 'Four',
          downloadedSize: 4000,
          totalSize: 4000,
        },
      ],
    })

    const wrapper = await mountActivityView()
    const vm = wrapper.vm as unknown as ActivityViewVm

    expect(vm.allActivityItems.map((item) => item.id)).toEqual(
      expect.arrayContaining(['d1', 'd2', 'd3', 'd4']),
    )
    expect(vm.filteredQueue).toHaveLength(4)
    expect(wrapper.find('[data-testid="import-download-d1"]').exists()).toBe(true)
  })

  it('does not show completed external downloads when the setting is disabled', async () => {
    mockSignalR()
    mockApi()
    mockConfigurationStore(false)
    mockLibraryStore()
    mockDownloadsStore({
      completedDownloads: [
        {
          id: 'completed-hidden',
          status: 'Completed',
          progress: 100,
          downloadClientId: 'SABnzbd',
          startedAt: new Date().toISOString(),
          title: 'Completed but hidden',
          downloadedSize: 1000,
          totalSize: 1000,
        },
      ],
    })

    const wrapper = await mountActivityView()
    const vm = wrapper.vm as unknown as ActivityViewVm

    expect(vm.allActivityItems).toHaveLength(0)
    expect(wrapper.text()).not.toContain('Completed but hidden')
  })

  it('does not show already imported downloads in the completed external list', async () => {
    mockSignalR()
    mockApi()
    mockConfigurationStore(true)
    mockLibraryStore()
    mockDownloadsStore({
      completedDownloads: [
        {
          id: 'already-imported',
          status: 'Moved',
          progress: 100,
          downloadClientId: 'SABnzbd',
          startedAt: new Date().toISOString(),
          title: 'Already imported',
          downloadedSize: 1000,
          totalSize: 1000,
        },
      ],
    })

    const wrapper = await mountActivityView()
    const vm = wrapper.vm as unknown as ActivityViewVm

    expect(vm.allActivityItems).toHaveLength(0)
    expect(wrapper.text()).not.toContain('Already imported')
  })

  it('does not recreate old completed entries after imported history leaves the recent window', async () => {
    mockSignalR()
    mockApi({
      getQueue: vi.fn(async () => ({
        items: [
          {
            id: 'old-imported-download',
            title: 'Old imported audiobook',
            status: 'completed',
            progress: 100,
            downloadClient: 'SABnzbd',
            downloadClientId: 'sab-client-1',
            downloadClientType: 'external',
            canPause: false,
            canRemove: true,
          },
        ],
        clients: [],
      })),
      getVerifiedImportDownloadIds: vi.fn(async () => ['old-imported-download']),
    })
    mockConfigurationStore(true)
    mockLibraryStore()
    mockDownloadsStore()

    const wrapper = await mountActivityView()

    expect(wrapper.text()).not.toContain('Old imported audiobook')
  })

  it('shows stalled replacement limits and scheduled retries in the queue', async () => {
    mockSignalR()
    mockApi({
      getQueue: vi.fn(async () => ({
        items: [0, 1, 3].map((limit) => ({
          id: `stalled-${limit}`,
          title: `Stalled book ${limit}`,
          status: 'downloading',
          progress: 20,
          downloadClient: 'Deluge',
          downloadClientId: 'deluge',
          downloadClientType: 'deluge',
          stallState: 'Stalled',
          automaticReplacementLimit: limit,
          replacementAttempts: 1,
          nextReplacementAt: '2099-01-01T00:00:00Z',
        })),
        clients: [],
      })),
    })
    mockConfigurationStore(true)
    mockLibraryStore()
    mockDownloadsStore()
    const wrapper = await mountActivityView()

    expect(wrapper.text()).toContain('Auto replacement off')
    expect(wrapper.text()).toContain('Replacement limit reached')
    expect(wrapper.text()).toContain('Retry after')
    expect(wrapper.text()).toContain('1/3 attempts')
  })

  it('Clear Completed dismisses visible completed entries without deleting download data', async () => {
    const dismiss = vi.fn(async () => ({ dismissed: 1 }))
    const confirm = vi.fn(() => true)
    vi.stubGlobal('confirm', confirm)
    mockSignalR()
    const api = mockApi({
      getQueue: vi.fn(async () => ({
        items: [
          {
            id: 'completed-to-dismiss',
            title: 'Completed but retained',
            status: 'completed',
            progress: 100,
            downloadClient: 'SABnzbd',
            downloadClientId: 'sab-client-1',
            downloadClientType: 'external',
            canPause: false,
            canRemove: true,
          },
        ],
        clients: [],
      })),
      dismissActivityEntries: dismiss,
    })
    mockConfigurationStore(true)
    mockLibraryStore()
    mockDownloadsStore()

    const wrapper = await mountActivityView()
    await wrapper.get('button').trigger('click')
    await flushPromises()

    expect(confirm).toHaveBeenCalledOnce()
    expect(dismiss).toHaveBeenCalledWith([
      expect.objectContaining({
        key: 'download:external:sab-client-1:completed-to-dismiss',
        version: '["completed","","",""]',
        downloadId: 'completed-to-dismiss',
      }),
    ])
    expect(api.cancelDownload).not.toHaveBeenCalled()
    expect(api.removeFromQueue).not.toHaveBeenCalled()
  })

  it('offers manual import for completed external downloads and resolves their Listenarr path', async () => {
    mockSignalR()
    mockApi({
      getQueue: vi.fn(async () => ({
        items: [
          {
            id: 'sab-1',
            title: 'Project Hail Mary',
            status: 'completed',
            progress: 100,
            size: 100,
            downloaded: 100,
            downloadSpeed: 0,
            quality: '',
            downloadClient: 'SABnzbd',
            downloadClientId: 'sab-1',
            downloadClientType: 'external',
            addedAt: new Date().toISOString(),
            canPause: false,
            canRemove: true,
            localPath: 'C:\\downloads\\Project Hail Mary',
          },
        ],
        clients: [],
        generatedAt: new Date().toISOString(),
        hasStaleData: false,
        hasUnavailableClients: false,
      })),
    })
    mockConfigurationStore(true)
    mockLibraryStore()
    mockDownloadsStore({
      completedDownloads: [
        {
          id: 'sab-1',
          status: 'Completed',
          progress: 100,
          downloadClientId: 'sab-1',
          startedAt: new Date().toISOString(),
          title: 'Project Hail Mary',
          downloadedSize: 100,
          totalSize: 100,
        },
      ],
    })

    const wrapper = await mountActivityView()
    const importButton = wrapper.get('[data-testid="import-download-sab-1"]')
    await importButton.trigger('click')
    await flushPromises()

    expect(wrapper.get('[data-testid="manual-import-modal"]').attributes('data-open')).toBe('true')
    expect(wrapper.get('[data-testid="manual-import-modal"]').attributes('data-path')).toBe(
      'C:\\downloads\\Project Hail Mary',
    )
  })

  it.each([
    ['NeedsAttention', 'Needs attention', true],
    ['RecheckRequired', 'Recheck required', false],
    ['IdentityUnverified', 'Check book link', false],
  ] as const)('offers safe recovery actions for %s', async (state, label, allowImport) => {
    mockSignalR()
    mockApi({
      getQueue: vi.fn(async () => ({
        items: [
          {
            id: 'missing-download',
            title: 'Dune',
            status: 'downloading',
            progress: 72,
            size: 100,
            downloaded: 72,
            downloadClient: 'Deluge',
            downloadClientId: 'deluge',
            downloadClientType: 'external',
            addedAt: new Date().toISOString(),
            canPause: false,
            canRemove: true,
            localPath: 'C:\\downloads\\B000R34YKC',
            selectionReason: '12 reported seeders.',
            recoveryState: state,
            recoveryReason: 'No confident audiobook match was found.',
          },
        ],
        clients: [],
        generatedAt: new Date().toISOString(),
        hasStaleData: false,
        hasUnavailableClients: false,
      })),
    })
    mockConfigurationStore(false)
    mockLibraryStore()
    mockDownloadsStore()

    const wrapper = await mountActivityView()

    const button = wrapper.find('[data-testid="import-download-missing-download"]')
    expect(button.exists()).toBe(allowImport)
    const visibleAction = allowImport ? button.text() : wrapper.get('.recovery-action').text()
    expect(visibleAction).toContain(allowImport ? 'Match / Import' : 'No confident audiobook match')
    expect(wrapper.text()).toContain('12 reported seeders.')
    expect(wrapper.text()).toContain(label)
  })

  it('filters the unified activity list by text', async () => {
    mockSignalR()
    mockApi()
    mockConfigurationStore(true)
    mockLibraryStore()
    mockDownloadsStore({
      completedDownloads: [
        {
          id: 'd1',
          status: 'Completed',
          progress: 100,
          downloadClientId: 'SABnzbd',
          startedAt: new Date().toISOString(),
          title: 'One',
          downloadedSize: 1000,
          totalSize: 1000,
        },
        {
          id: 'd2',
          status: 'Completed',
          progress: 100,
          downloadClientId: 'qbittorrent',
          startedAt: new Date().toISOString(),
          title: 'Two',
          downloadedSize: 2000,
          totalSize: 2000,
        },
      ],
    })

    const wrapper = await mountActivityView()
    const vm = wrapper.vm as unknown as ActivityViewVm

    vm.filterText = 'two'
    await flushPromises()

    expect(vm.filteredQueue).toHaveLength(1)
    expect(vm.filteredQueue[0]?.id).toBe('d2')
  })

  it('removes a queue-backed item from the client', async () => {
    const queueItem = {
      id: 'q1',
      title: 'Queue Item',
      status: 'downloading',
      progress: 50,
      size: 1000,
      downloaded: 500,
      downloadClientId: 'qbittorrent',
      downloadClient: 'qbittorrent',
      canRemove: true,
    }

    mockSignalR()
    const apiService = mockApi({
      getQueue: vi.fn(async () => [queueItem]),
    })
    mockConfigurationStore(false)
    mockLibraryStore()
    mockDownloadsStore()

    const wrapper = await mountActivityView()
    const vm = wrapper.vm as unknown as ActivityViewVm
    const item = vm.allActivityItems.find((entry) => entry.id === 'q1')

    expect(item).toBeDefined()

    await vm.removeFromQueue(item!)
    expect(vm.showRemoveModal).toBe(true)
    expect(vm.clientHasQueueEntry).toBe(true)

    await vm.confirmRemove('clientDeleteData')
    expect(apiService.removeQueueItem).toHaveBeenCalledWith('q1', 'clientDeleteData', 'qbittorrent')
  })

  it('keeps the dialog open and shows the reason when client removal fails', async () => {
    mockSignalR()
    const queueItem = {
      id: 'q1',
      title: 'Queue Item',
      status: 'downloading',
      progress: 10,
      size: 100,
      downloaded: 10,
      downloadSpeed: 0,
      eta: null,
      quality: 'MP3',
      canPause: false,
      canRemove: true,
      downloadClient: 'Deluge',
      downloadClientId: 'deluge',
      downloadClientType: 'deluge',
    }
    const apiService = mockApi({ getQueue: vi.fn(async () => [queueItem]) })
    apiService.removeQueueItem = vi.fn(async () => ({
      success: false,
      message: 'Client unavailable',
      errorCode: 'client_unavailable',
    }))
    mockConfigurationStore(false)
    mockLibraryStore()
    mockDownloadsStore()

    const wrapper = await mountActivityView()
    const vm = wrapper.vm as unknown as ActivityViewVm
    const item = vm.allActivityItems.find((entry) => entry.id === 'q1')

    await vm.removeFromQueue(item!)
    await vm.confirmRemove('clientKeepFiles')

    expect(vm.showRemoveModal).toBe(true)
    expect(vm.removeError).toBe('Client unavailable')
  })
  it('offers Listenarr-only removal when an external item is no longer in the client queue', async () => {
    mockSignalR()
    const apiService = mockApi({
      getQueue: vi.fn(async () => []),
    })
    mockConfigurationStore(true)
    mockLibraryStore()
    const downloadsStore = mockDownloadsStore({
      completedDownloads: [
        {
          id: 'ext-1',
          status: 'Completed',
          progress: 100,
          downloadClientId: 'SABnzbd',
          startedAt: new Date().toISOString(),
          title: 'Completed External',
          downloadedSize: 100,
          totalSize: 100,
        },
      ],
    })

    const wrapper = await mountActivityView()
    const vm = wrapper.vm as unknown as ActivityViewVm
    const item = vm.allActivityItems.find((entry) => entry.id === 'ext-1')

    expect(item).toBeDefined()

    await vm.removeFromQueue(item!)
    expect(vm.showRemoveModal).toBe(true)
    expect(vm.clientHasQueueEntry).toBe(false)

    await vm.confirmRemove('listenarrOnly')
    expect(apiService.removeQueueItem).toHaveBeenCalledWith('ext-1', 'listenarrOnly', 'SABnzbd')
    expect(downloadsStore.loadDownloads).toHaveBeenCalled()
  })

  it('deduplicates failed queue items against failed download records', async () => {
    const queueFailed = {
      id: 'q1',
      title: 'Queue Failed',
      status: 'failed',
      progress: 0,
      size: 0,
      downloaded: 0,
      downloadClientId: 'qbittorrent',
      downloadClient: 'qbittorrent',
    }

    mockSignalR()
    mockApi({
      getQueue: vi.fn(async () => [queueFailed]),
    })
    mockConfigurationStore(false)
    mockLibraryStore()
    mockDownloadsStore({
      failedDownloads: [
        {
          id: 'q1',
          status: 'Failed',
          progress: 0,
          downloadClientId: 'qbittorrent',
          title: 'Queue Failed (DB copy)',
        },
        { id: 'd1', status: 'Failed', progress: 0, downloadClientId: 'DDL', title: 'DDL Failed' },
      ],
    })

    const wrapper = await mountActivityView()
    const vm = wrapper.vm as unknown as ActivityViewVm

    expect(vm.allActivityItems).toHaveLength(2)
    expect(vm.allActivityItems.filter((item) => item.id === 'q1')).toHaveLength(1)
    expect(vm.allActivityItems.some((item) => item.id === 'd1')).toBe(true)
  })

  it('removes a failed DDL download through Listenarr cancellation', async () => {
    mockSignalR()
    const apiService = mockApi()
    mockConfigurationStore(false)
    mockLibraryStore()
    const downloadsStore = mockDownloadsStore({
      failedDownloads: [
        { id: 'd1', status: 'Failed', progress: 0, downloadClientId: 'DDL', title: 'DDL Failed' },
      ],
    })

    const wrapper = await mountActivityView()
    const vm = wrapper.vm as unknown as ActivityViewVm
    const item = vm.allActivityItems.find((entry) => entry.id === 'd1')

    expect(item).toBeDefined()

    await vm.removeFromQueue(item!)
    expect(vm.clientHasQueueEntry).toBe(true)

    await vm.confirmRemove()
    expect(apiService.cancelDownload).toHaveBeenCalledWith('d1')
    expect(downloadsStore.loadDownloads).toHaveBeenCalled()
  })

  it('maps ImportPending and ImportBlocked downloads to activity rows', async () => {
    mockSignalR()
    mockApi()
    mockConfigurationStore(false)
    mockLibraryStore()
    mockDownloadsStore({
      activeDownloads: [
        {
          id: 'd-importpending',
          title: 'Import Pending',
          status: 'ImportPending',
          progress: 99,
          totalSize: 1000,
          downloadedSize: 990,
          downloadClientId: 'qbittorrent',
          startedAt: new Date().toISOString(),
        },
      ],
      failedDownloads: [
        {
          id: 'd-importblocked',
          title: 'Import Blocked',
          status: 'ImportBlocked',
          progress: 100,
          totalSize: 1000,
          downloadedSize: 1000,
          downloadClientId: 'qbittorrent',
          startedAt: new Date().toISOString(),
        },
      ],
    })

    const wrapper = await mountActivityView()
    const vm = wrapper.vm as unknown as ActivityViewVm

    expect(vm.allActivityItems.find((item) => item.id === 'd-importpending')?.status).toBe(
      'importpending',
    )
    expect(vm.allActivityItems.find((item) => item.id === 'd-importblocked')?.status).toBe(
      'importblocked',
    )
  })

  it('shows unavailable client health even when no queue items are returned', async () => {
    mockSignalR()
    mockApi({
      getQueue: vi.fn(async () => ({
        items: [],
        clients: [
          {
            clientId: 'qb-1',
            clientName: 'qBittorrent',
            clientType: 'qbittorrent',
            snapshotState: 'unavailable',
            isStaleSnapshot: false,
            isUnavailable: true,
            snapshotFailureReason: 'timeout',
            itemCount: 0,
          },
        ],
        generatedAt: new Date().toISOString(),
        hasStaleData: false,
        hasUnavailableClients: true,
      })),
    })
    mockConfigurationStore(false)
    mockLibraryStore()
    mockDownloadsStore()

    const wrapper = await mountActivityView()
    const vm = wrapper.vm as unknown as ActivityViewVm

    expect(vm.queueHealthClients).toHaveLength(1)
    expect(vm.queueHealthClients[0]?.name).toBe('qBittorrent')
    expect(wrapper.text()).toContain('Some queue data is unavailable')
    expect(wrapper.text()).toContain('qBittorrent unavailable after a timeout')
  })

  it('keeps client health in a fixed-position expandable status control across recovery', async () => {
    mockSignalR()
    mockApi({
      getQueue: vi.fn(async () => ({
        items: [
          {
            id: 'q1',
            title: 'Test audiobook',
            status: 'downloading',
            progress: 40,
            size: 1000,
            downloaded: 400,
            downloadClient: 'Deluge',
            downloadClientId: 'deluge-1',
            isStaleSnapshot: true,
            snapshotAgeSeconds: 5,
            snapshotFailureReason: 'client-error',
          },
        ],
        clients: [
          {
            clientId: 'deluge-1',
            clientName: 'Deluge',
            clientType: 'deluge',
            snapshotState: 'cached',
            isStaleSnapshot: true,
            isUnavailable: false,
            snapshotAgeSeconds: 5,
            snapshotFailureReason: 'client-error',
            itemCount: 1,
          },
        ],
        generatedAt: new Date().toISOString(),
        hasStaleData: true,
        hasUnavailableClients: false,
      })),
    })
    mockConfigurationStore(false)
    mockLibraryStore()
    mockDownloadsStore()

    const wrapper = await mountActivityView()
    const vm = wrapper.vm as unknown as ActivityViewVm
    const status = wrapper.get('.queue-health-details')
    const queue = wrapper.get('.activity-list')

    expect(status.element.tagName).toBe('DETAILS')
    expect(wrapper.find('.queue-health-banner').exists()).toBe(false)
    expect(wrapper.text()).toContain('Deluge using cached data 5s old after a client error')

    vm.applyQueueSnapshot({
      items: [
        {
          id: 'q1',
          title: 'Test audiobook',
          status: 'downloading',
          progress: 40,
          size: 1000,
          downloaded: 400,
          downloadClient: 'Deluge',
          downloadClientId: 'deluge-1',
        },
      ],
      clients: [
        {
          clientId: 'deluge-1',
          clientName: 'Deluge',
          clientType: 'deluge',
          snapshotState: 'live',
          isStaleSnapshot: false,
          isUnavailable: false,
          itemCount: 1,
        },
      ],
      generatedAt: new Date().toISOString(),
      hasStaleData: false,
      hasUnavailableClients: false,
    })
    await flushPromises()

    expect(wrapper.get('.queue-health-details').element).toBe(status.element)
    expect(wrapper.get('.activity-list').element).toBe(queue.element)
    expect(wrapper.text()).toContain('All download clients healthy')
    expect(wrapper.find('.queue-health-banner').exists()).toBe(false)
  })

  it('prefers the queue snapshot over a DDL active download with the same tracked id', async () => {
    mockSignalR()
    mockApi({
      getQueue: vi.fn(async () => ({
        items: [
          {
            id: 'ddl-alice',
            title: 'Alice in Wonderland',
            status: 'downloading',
            progress: 42,
            size: 1000,
            downloaded: 420,
            downloadSpeed: 0,
            quality: 'M4B',
            downloadClient: 'Direct Download',
            downloadClientId: 'DDL',
            downloadClientType: 'ddl',
            addedAt: new Date().toISOString(),
            canPause: false,
            canRemove: true,
          },
        ],
        clients: [],
        generatedAt: new Date().toISOString(),
        hasStaleData: false,
        hasUnavailableClients: false,
      })),
    })
    mockConfigurationStore(false)
    mockLibraryStore()
    mockDownloadsStore({
      activeDownloads: [
        {
          id: 'ddl-alice',
          title: 'Alice in Wonderland',
          status: 'Queued',
          progress: 0,
          totalSize: 1000,
          downloadedSize: 0,
          downloadClientId: 'DDL',
          startedAt: new Date().toISOString(),
        },
      ],
    })

    const wrapper = await mountActivityView()
    const vm = wrapper.vm as unknown as ActivityViewVm

    expect(vm.allActivityItems).toHaveLength(1)
    expect(vm.allActivityItems[0]?.id).toBe('ddl-alice')
    expect(vm.allActivityItems[0]?.status).toBe('downloading')
    expect(vm.allActivityItems[0]?.progress).toBe(42)
    expect(vm.allActivityItems[0]?.downloadClientType).toBe('ddl')
  })

  it('prefers the queue snapshot over an external active download with the same tracked id', async () => {
    mockSignalR()
    mockApi({
      getQueue: vi.fn(async () => ({
        items: [
          {
            id: 'tracked-artemis',
            title: 'Artemis',
            status: 'completed',
            progress: 100,
            size: 489100000,
            downloaded: 489100000,
            downloadSpeed: 77300,
            quality: 'Unknown',
            downloadClient: 'QBIT',
            downloadClientId: 'qb-1',
            downloadClientType: 'qbittorrent',
            addedAt: new Date().toISOString(),
            canPause: false,
            canRemove: true,
          },
        ],
        clients: [],
        generatedAt: new Date().toISOString(),
        hasStaleData: false,
        hasUnavailableClients: false,
      })),
    })
    mockConfigurationStore(true)
    mockLibraryStore()
    mockDownloadsStore({
      activeDownloads: [
        {
          id: 'tracked-artemis',
          title: 'Artemis',
          status: 'Downloading',
          progress: 100,
          totalSize: 489100000,
          downloadedSize: 489100000,
          downloadClientId: 'qb-1',
          startedAt: new Date().toISOString(),
        },
      ],
    })

    const wrapper = await mountActivityView()
    const vm = wrapper.vm as unknown as ActivityViewVm

    expect(vm.allActivityItems).toHaveLength(1)
    expect(vm.allActivityItems[0]?.id).toBe('tracked-artemis')
    expect(vm.allActivityItems[0]?.status).toBe('completed')
    expect(vm.allActivityItems[0]?.title).toBe('Artemis')
  })

  it('shows a durable Quick Add operation before a download-client ID exists', async () => {
    mockSignalR()
    mockApi({
      getQuickAddOperations: vi.fn(async () => [
        {
          id: 'operation-42',
          audiobookId: 42,
          audiobookTitle: 'Quick Added Book',
          state: 'SearchPending',
          attempt: 0,
          createdAt: new Date().toISOString(),
          updatedAt: new Date().toISOString(),
        },
      ]),
    })
    mockConfigurationStore(false)
    mockLibraryStore([{ id: 42, title: 'Quick Added Book' }])
    mockDownloadsStore()

    const wrapper = await mountActivityView()

    expect(wrapper.text()).toContain('Quick Added Book')
    expect(wrapper.text()).toContain('Search Pending')
    expect(wrapper.findAll('.activity-row')).toHaveLength(1)
    expect(wrapper.text()).not.toContain('Retry Search')
    expect(wrapper.text()).toContain('Manual Search')
  })

  it('shows no matching releases and persists dismissal without removing files or jobs', async () => {
    mockSignalR()
    const api = mockApi({
      getQuickAddOperations: vi.fn(async () => [
        {
          id: 'operation-43',
          audiobookId: 43,
          audiobookTitle: 'No Match Book',
          state: 'NoMatchingReleases',
          attempt: 0,
          createdAt: new Date().toISOString(),
          updatedAt: new Date().toISOString(),
        },
      ]),
      getAutomaticSearchHistory: vi.fn(async () => [
        {
          id: 5,
          audiobookId: 43,
          searchTimestamp: new Date().toISOString(),
          finalOutcome: 'NoReleases',
          rejectionReasons: [],
          submissionAttempts: [],
          indexersQueried: [],
          resultsReturned: 0,
        },
      ]),
    })
    mockConfigurationStore(false)
    mockLibraryStore([{ id: 43, title: 'No Match Book' }])
    mockDownloadsStore()

    const wrapper = await mountActivityView()

    expect(wrapper.text()).toContain('No Matching Releases')
    expect(wrapper.text()).toContain('Retry Search')
    await wrapper.get('button.activity-action-button').trigger('click')
    await flushPromises()
    expect(api.retryQuickAddOperation).toHaveBeenCalledWith('operation-43')
    await wrapper.get('[aria-label="Dismiss No Match Book from Activity"]').trigger('click')
    await flushPromises()

    expect(api.dismissActivityEntries).toHaveBeenCalledWith([
      expect.objectContaining({ key: 'quick-add:operation-43', audiobookId: 43 }),
    ])
    expect(wrapper.findAll('.activity-row')).toHaveLength(0)
  })

  it('does not show a Quick Add row when its associated download is already visible', async () => {
    mockSignalR()
    mockApi({
      getQueue: vi.fn(async () => [
        {
          id: 'download-1',
          title: 'Queued Book',
          audiobookId: 44,
          status: 'downloading',
          progress: 20,
          size: 100,
          downloaded: 20,
          downloadSpeed: 1,
          quality: '',
          downloadClient: 'Deluge',
          downloadClientId: 'deluge',
          downloadClientType: 'torrent',
          addedAt: new Date().toISOString(),
          canPause: false,
          canRemove: false,
        },
      ]),
      getRecentHistory: vi.fn(async () => [
        {
          id: 103,
          audiobookId: 44,
          audiobookTitle: 'Queued Book',
          eventType: 'Added',
          source: 'AddNew',
          timestamp: new Date().toISOString(),
          data: '{"autoSearch":true}',
        },
      ]),
      getQuickAddOperations: vi.fn(async () => [
        {
          id: 'operation-44',
          audiobookId: 44,
          audiobookTitle: 'Queued Book',
          state: 'Downloading',
          downloadId: 'download-1',
          attempt: 0,
          createdAt: new Date().toISOString(),
          updatedAt: new Date().toISOString(),
        },
      ]),
    })
    mockConfigurationStore(false)
    mockLibraryStore([{ id: 44, title: 'Queued Book' }])
    mockDownloadsStore()

    const wrapper = await mountActivityView()

    expect(wrapper.findAll('.activity-row')).toHaveLength(1)
    expect(wrapper.text()).not.toContain('Search Queued')
  })

  it('restores dismissed Quick Add operations from persistent server state', async () => {
    mockSignalR()
    mockApi({
      getQuickAddOperations: vi.fn(async () => [
        {
          id: 'operation-45',
          audiobookId: 45,
          audiobookTitle: 'Dismissed Book',
          state: 'SearchPending',
          attempt: 0,
          createdAt: new Date().toISOString(),
          updatedAt: new Date().toISOString(),
        },
      ]),
      getActivityDismissals: vi.fn(async () => [
        { key: 'quick-add:operation-45', version: '["searching","","Search Pending",""]' },
      ]),
    })
    mockConfigurationStore(false)
    mockLibraryStore([{ id: 45, title: 'Dismissed Book' }])
    mockDownloadsStore()

    const wrapper = await mountActivityView()

    expect(wrapper.findAll('.activity-row')).toHaveLength(0)
  })

  it('shows dismissed Activity again after a meaningful Quick Add state transition', async () => {
    let state = 'NoMatchingReleases'
    const dismissals: Array<{ key: string; version: string }> = []
    mockSignalR()
    const api = mockApi({
      getActivityDismissals: vi.fn(async () => dismissals),
      dismissActivityEntries: vi.fn(async (entries: Array<{ key: string; version: string }>) => {
        dismissals.push(...entries)
        return { dismissed: entries.length }
      }),
      getQuickAddOperations: vi.fn(async () => [
        {
          id: 'operation-transition',
          audiobookId: 46,
          audiobookTitle: 'Transition Book',
          state,
          attempt: 1,
          failureReason: state === 'NoMatchingReleases' ? 'No releases found' : undefined,
          createdAt: new Date().toISOString(),
          updatedAt: new Date().toISOString(),
        },
      ]),
    })
    mockConfigurationStore(false)
    mockLibraryStore([{ id: 46, title: 'Transition Book' }])
    mockDownloadsStore()

    const wrapper = await mountActivityView()
    await wrapper.get('[aria-label="Dismiss Transition Book from Activity"]').trigger('click')
    await flushPromises()
    expect(wrapper.findAll('.activity-row')).toHaveLength(0)

    state = 'Searching'
    await (wrapper.vm as unknown as ActivityViewVm).refreshQueue()
    await flushPromises()

    expect(wrapper.findAll('.activity-row')).toHaveLength(1)
    expect(api.dismissActivityEntries).toHaveBeenCalledWith([
      expect.objectContaining({
        key: 'quick-add:operation-transition',
        version: '["failed","","No Matching Releases","No releases found"]',
      }),
    ])
  })

  it('consolidates identical client operations without hiding separate submissions', async () => {
    mockSignalR()
    mockApi()
    mockConfigurationStore(false)
    mockLibraryStore()
    mockDownloadsStore({
      failedDownloads: [
        {
          id: 'internal-download-1',
          status: 'ImportBlocked',
          progress: 100,
          downloadClientId: 'sab-client',
          title: 'Repeated import',
          startedAt: '2026-01-01T00:00:00Z',
          metadata: { ClientDownloadId: 'sab-job-1', 'Recovery.State': 'ImportFailed' },
        },
        {
          id: 'internal-download-2',
          status: 'ImportBlocked',
          progress: 100,
          downloadClientId: 'sab-client',
          title: 'Repeated import',
          startedAt: '2026-01-02T00:00:00Z',
          metadata: { ClientDownloadId: 'sab-job-1', 'Recovery.State': 'ImportFailed' },
        },
        {
          id: 'internal-download-3',
          status: 'ImportBlocked',
          progress: 100,
          downloadClientId: 'sab-client',
          title: 'Repeated import',
          startedAt: '2026-01-03T00:00:00Z',
          metadata: { ClientDownloadId: 'sab-job-2', 'Recovery.State': 'ImportFailed' },
        },
      ],
    })

    const wrapper = await mountActivityView()
    const vm = wrapper.vm as unknown as ActivityViewVm

    expect(vm.allActivityItems).toHaveLength(2)
    const firstOperation = vm.allActivityItems.find(
      (item) => item.activityOperationIdentity === 'sab-client:sab-job-1',
    )
    expect(firstOperation?.activityAssociatedDownloadIds).toEqual([
      'internal-download-1',
      'internal-download-2',
    ])
  })

  it('restores an archived tracking row without queuing a download', async () => {
    mockSignalR()
    const restore = vi.fn(async () => undefined)
    const api = mockApi({
      getIgnoredDownloads: vi.fn(async () => [
        {
          id: 'old',
          status: 'ImportBlocked',
          title: 'Past attempt',
          archivedAt: '2026-12-27T06:00:00Z',
        },
      ]),
      restoreDownloadMonitoring: restore,
    })
    mockConfigurationStore(false)
    mockLibraryStore()
    mockDownloadsStore()

    const wrapper = await mountActivityView()
    await wrapper.findAll('[role="tab"]')[3]!.trigger('click')
    await flushPromises()
    expect(wrapper.text()).toContain('Past attempt')
    const button = wrapper.get('.activity-record-list button')
    expect(button.text()).toBe('Restore record')
    await button.trigger('click')
    await flushPromises()
    expect(restore).toHaveBeenCalledWith('old')
    expect(api.searchAndDownload).not.toHaveBeenCalled()
  })

  it('separates searchable persistent history from the live queue', async () => {
    mockSignalR()
    const api = mockApi({
      getHistory: vi.fn(async () => ({
        history: [],
        total: 0,
        limit: 50,
        offset: 0,
      })),
    })
    mockConfigurationStore(false)
    mockLibraryStore()
    mockDownloadsStore()

    const wrapper = await mountActivityView()
    expect(wrapper.findAll('[role="tab"]').map((tab) => tab.text())).toEqual([
      'Queue',
      'History',
      'Blocklist',
      'Ignored & Archived',
    ])

    await wrapper.findAll('[role="tab"]')[1]!.trigger('click')
    await flushPromises()

    expect(api.getHistory).toHaveBeenCalledWith(
      50,
      0,
      expect.objectContaining({ searchTerm: '', eventType: '', outcome: '' }),
    )
    expect(wrapper.find('.activity-history-list').exists()).toBe(true)
    expect(wrapper.find('.activity-list').exists()).toBe(false)
  })
})
