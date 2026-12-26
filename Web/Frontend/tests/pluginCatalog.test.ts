import assert from 'node:assert/strict'
import test from 'node:test'
import { getPluginDetail, getPlugins } from '../src/services/site.ts'

test('plugin catalog returns categories with the requested sorted page', async (t) => {
  t.mock.method(globalThis, 'fetch', async (url) => {
    const { pathname, searchParams } = new URL(url, 'https://example.invalid')
    assert.equal(pathname, '/api/plugins')
    assert.equal(searchParams.get('SortBy'), 'name')
    assert.equal(searchParams.get('SortOrder'), 'asc')
    assert.equal(searchParams.get('Page'), '2')
    assert.equal(searchParams.get('PageSize'), '20')
    return Response.json({ items: [], categories: ['Tools'] })
  })
  const catalog = await getPlugins({ sort: 'name', sortOrder: 'asc', page: 2, pageSize: 20 })
  assert.deepEqual(catalog.categories, ['Tools'])
})

test('plugin detail requests a compact page of archived versions', async (t) => {
  t.mock.method(globalThis, 'fetch', async (url) => {
    const { pathname, searchParams } = new URL(url, 'https://example.invalid')
    assert.equal(pathname, '/api/plugins/Example')
    assert.equal(searchParams.get('view'), 'compact')
    assert.equal(searchParams.get('archive_page'), '3')
    assert.equal(searchParams.get('archive_page_size'), '5')
    return Response.json({ archivedTotalPages: 7 })
  })
  const detail = await getPluginDetail('Example', { archivePage: 3, archivePageSize: 5 })
  assert.equal(detail.archivedTotalPages, 7)
})
