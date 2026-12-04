import assert from 'node:assert/strict'
import test from 'node:test'
import { browsePath, downloadPath, storagePathFromBrowseLocation } from '../src/utils/format.ts'

test('storage links encode raw segments and preserve directory separators', () => {
  assert.equal(downloadPath('Tool/C# SDK.zip'), '/download/Tool/C%23%20SDK.zip')
  assert.equal(browsePath('Tool/工具 #100%'), '/browse/Tool/%E5%B7%A5%E5%85%B7%20%23100%25')
  assert.equal(downloadPath(), '#')
  assert.equal(browsePath(), '/browse')
})

test('public browse location decodes percent sequences exactly once', () => {
  const raw = 'Tool/工具 #100%/SDK %2F.zip'
  const url = new URL(browsePath(raw), 'https://example.invalid')
  assert.equal(url.hash, '')
  assert.equal(storagePathFromBrowseLocation(url.pathname), raw)
  assert.equal(storagePathFromBrowseLocation('/browse/'), '')
})
