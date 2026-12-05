import { useEffect, useState, useRef, useCallback } from 'react'
import {
  ArrowUpTrayIcon,
  PhotoIcon,
  TrashIcon,
  XMarkIcon,
  SunIcon,
  MoonIcon,
  ExclamationCircleIcon,
  ExclamationTriangleIcon,
  ClockIcon,
  CheckBadgeIcon,
  ArrowPathIcon,
  CircleStackIcon,
  QueueListIcon,
  CpuChipIcon,
  Squares2X2Icon,
} from '@heroicons/react/24/outline'
import styles from './App.module.css'

interface Image {
  id: number
  fileName: string
  contentType: string
  size: number
  thumbnailStatus: 'processing' | 'ready' | 'failed'
  uploadedAt: string
}

type Theme = 'light' | 'dark'

const pipeline = [
  { label: 'Upload API', icon: ArrowUpTrayIcon },
  { label: 'Blob Storage', icon: CircleStackIcon },
  { label: 'Thumbnails queue', icon: QueueListIcon },
  { label: 'Thumbnail worker', icon: CpuChipIcon },
  { label: 'Catalog grid', icon: Squares2X2Icon },
]

// "field-chronograph-watch.jpg" -> "Field Chronograph Watch"
function productName(fileName: string) {
  const base = fileName.replace(/\.[^.]+$/, '').replace(/[-_]+/g, ' ').trim()
  return base.replace(/\b\w/g, c => c.toUpperCase()) || fileName
}

function formatLabel(contentType: string) {
  return contentType.replace('image/', '').toUpperCase()
}

function timeAgo(iso: string) {
  // The API returns UTC timestamps without a zone designator.
  const uploaded = new Date(/[zZ]|[+-]\d\d:\d\d$/.test(iso) ? iso : `${iso}Z`).getTime()
  const seconds = Math.max(0, Math.round((Date.now() - uploaded) / 1000))
  if (seconds < 60) return 'just now'
  const minutes = Math.round(seconds / 60)
  if (minutes < 60) return `${minutes} min ago`
  const hours = Math.round(minutes / 60)
  if (hours < 24) return `${hours} h ago`
  return new Date(uploaded).toLocaleDateString()
}

async function problemMessage(body: string, fallback: string) {
  try {
    const problem = JSON.parse(body)
    return problem.detail || problem.title || fallback
  } catch {
    return fallback
  }
}

function getInitialTheme(): Theme {
  const current = document.documentElement.dataset.theme
  return current === 'dark' ? 'dark' : 'light'
}

function App() {
  const [images, setImages] = useState<Image[]>([])
  const [uploading, setUploading] = useState(false)
  const [uploadProgress, setUploadProgress] = useState(0)
  const fileInputRef = useRef<HTMLInputElement>(null)
  const dragCounter = useRef(0)
  const [isDragging, setIsDragging] = useState(false)
  const [selectedImage, setSelectedImage] = useState<Image | null>(null)
  const [antiforgeryToken, setAntiforgeryToken] = useState<string | null>(null)
  const [errorMessage, setErrorMessage] = useState<string | null>(null)
  const [theme, setTheme] = useState<Theme>(getInitialTheme)
  const closeButtonRef = useRef<HTMLButtonElement>(null)
  const lastFocusedRef = useRef<HTMLElement | null>(null)
  const latestFetchRef = useRef(0)

  // Fetch antiforgery token and images on mount
  useEffect(() => {
    fetchAntiforgeryToken()
    fetchImages()
  }, [])

  const toggleTheme = () => {
    setTheme(prev => {
      const next = prev === 'dark' ? 'light' : 'dark'
      document.documentElement.dataset.theme = next
      try {
        localStorage.setItem('lumina-theme', next)
      } catch {
        /* storage may be unavailable; theme still applies for this session */
      }
      return next
    })
  }

  const fetchAntiforgeryToken = async () => {
    try {
      const response = await fetch('/api/antiforgery')
      if (!response.ok) throw new Error(`HTTP ${response.status}`)
      const data = await response.json()
      setAntiforgeryToken(data.token)
    } catch (error) {
      console.error('Failed to fetch antiforgery token:', error)
    }
  }

  // Poll quickly while thumbnails are processing, and slowly otherwise so photos added
  // from the Aspire dashboard commands show up without a reload.
  useEffect(() => {
    const hasPendingThumbnails = images.some(img => img.thumbnailStatus === 'processing')
    const interval = setInterval(fetchImages, hasPendingThumbnails ? 2000 : 8000)
    return () => clearInterval(interval)
  }, [images])

  // Keep the last good list when a request fails (for example a problem details response
  // while SQL is unavailable); the next poll retries. Polls and the refreshes after an upload
  // or delete can overlap, so only the newest request updates the list: a slower, older
  // response would bring back a photo that was just deleted.
  const fetchImages = async () => {
    const fetchId = ++latestFetchRef.current
    try {
      const response = await fetch('/api/images')
      if (!response.ok) throw new Error(`HTTP ${response.status}`)
      const data: unknown = await response.json()
      if (!Array.isArray(data)) throw new Error('Expected an array of photos')
      if (fetchId === latestFetchRef.current) setImages(data as Image[])
    } catch (error) {
      console.error('Failed to fetch images:', error)
    }
  }

  const handleFileSelect = async (files: FileList | null) => {
    if (!files || files.length === 0) return

    const file = files[0]
    if (!file.type.startsWith('image/')) {
      setErrorMessage('That file isn’t an image. Try a .jpg, .png, .gif, or .webp.')
      return
    }

    if (!antiforgeryToken) {
      setErrorMessage('Security token not available. Please refresh the page.')
      return
    }

    setErrorMessage(null)
    setUploading(true)
    setUploadProgress(0)

    const formData = new FormData()
    formData.append('file', file)

    try {
      const xhr = new XMLHttpRequest()

      xhr.upload.addEventListener('progress', (e) => {
        if (e.lengthComputable) {
          const percent = (e.loaded / e.total) * 100
          setUploadProgress(Math.round(percent))
        }
      })

      xhr.addEventListener('load', () => {
        if (xhr.status === 201) {
          fetchImages()
          setUploadProgress(0)
          setUploading(false)
          if (fileInputRef.current) {
            fileInputRef.current.value = ''
          }
        } else {
          problemMessage(xhr.responseText, 'Upload failed. Please try again.').then(setErrorMessage)
          setUploading(false)
        }
      })

      xhr.addEventListener('error', () => {
        setErrorMessage('Upload failed. Please try again.')
        setUploading(false)
      })

      xhr.open('POST', '/api/images')
      xhr.setRequestHeader('RequestVerificationToken', antiforgeryToken)
      xhr.send(formData)
    } catch (error) {
      console.error('Upload failed:', error)
      setErrorMessage('Upload failed. Please try again.')
      setUploading(false)
    }
  }

  const handleDragEnter = (e: React.DragEvent) => {
    e.preventDefault()
    dragCounter.current++
    if (e.dataTransfer.items && e.dataTransfer.items.length > 0) {
      setIsDragging(true)
    }
  }

  const handleDragLeave = (e: React.DragEvent) => {
    e.preventDefault()
    dragCounter.current--
    if (dragCounter.current === 0) {
      setIsDragging(false)
    }
  }

  const handleDragOver = (e: React.DragEvent) => {
    e.preventDefault()
  }

  const handleDrop = (e: React.DragEvent) => {
    e.preventDefault()
    setIsDragging(false)
    dragCounter.current = 0

    if (e.dataTransfer.files && e.dataTransfer.files.length > 0) {
      handleFileSelect(e.dataTransfer.files)
      e.dataTransfer.clearData()
    }
  }

  const handleDelete = async (id: number) => {
    if (!confirm('Delete this photo?')) return

    if (!antiforgeryToken) {
      setErrorMessage('Security token not available. Please refresh the page.')
      return
    }

    try {
      const response = await fetch(`/api/images/${id}`, {
        method: 'DELETE',
        headers: {
          'RequestVerificationToken': antiforgeryToken
        }
      })
      if (!response.ok && response.status !== 404) {
        setErrorMessage(await problemMessage(await response.text(), 'Delete failed. Please try again.'))
        return
      }
      if (selectedImage?.id === id) {
        setSelectedImage(null)
      }
      fetchImages()
    } catch (error) {
      console.error('Delete failed:', error)
      setErrorMessage('Delete failed. Please try again.')
    }
  }

  const openLightbox = (image: Image) => {
    lastFocusedRef.current = document.activeElement as HTMLElement
    setSelectedImage(image)
  }

  const closeLightbox = useCallback(() => {
    setSelectedImage(null)
    lastFocusedRef.current?.focus()
  }, [])

  // Lightbox keyboard handling + focus management
  useEffect(() => {
    if (!selectedImage) return
    closeButtonRef.current?.focus()
    const onKeyDown = (e: KeyboardEvent) => {
      if (e.key === 'Escape') {
        closeLightbox()
      }
    }
    document.addEventListener('keydown', onKeyDown)
    return () => document.removeEventListener('keydown', onKeyDown)
  }, [selectedImage, closeLightbox])

  const formatFileSize = (bytes: number) => {
    if (bytes < 1024) return bytes + ' B'
    if (bytes < 1024 * 1024) return (bytes / 1024).toFixed(1) + ' KB'
    return (bytes / (1024 * 1024)).toFixed(1) + ' MB'
  }

  const processingCount = images.filter(img => img.thumbnailStatus === 'processing').length
  const failedCount = images.filter(img => img.thumbnailStatus === 'failed').length
  const readyCount = images.length - processingCount - failedCount
  const statusMessage = uploading
    ? `Uploading, ${uploadProgress} percent complete.`
    : processingCount > 0
      ? `${processingCount} thumbnail${processingCount === 1 ? '' : 's'} still processing.`
      : failedCount > 0
        ? `${failedCount} thumbnail${failedCount === 1 ? '' : 's'} failed.`
        : ''

  return (
    <>
      <a className="skip-link" href="#main">Skip to content</a>

      <div className={styles.app}>
        <header className={styles.topbar}>
          <div className={styles.brand}>
            <span className={styles.brandMark} aria-hidden="true">
              <svg viewBox="0 0 24 24" fill="none" stroke="currentColor" strokeWidth="2" strokeLinecap="round" strokeLinejoin="round">
                <circle cx="12" cy="12" r="8" />
                <circle cx="12" cy="12" r="2.6" fill="currentColor" stroke="none" />
                <path d="M12 4v4M20 12h-4M12 20v-4M4 12h4" />
              </svg>
            </span>
            <span className={styles.brandText}>
              <span className={styles.brandName}>Lumina</span>
              <span className={styles.brandTag}>Catalog photo studio</span>
            </span>
          </div>

          <div className={styles.topbarActions}>
            <span className={`${styles.statPill} ${processingCount === 0 && failedCount > 0 ? styles.statPillFailed : ''}`}>
              {processingCount > 0
                ? <><ArrowPathIcon aria-hidden="true" className={styles.spinning} />{processingCount} processing</>
                : failedCount > 0
                  ? <><ExclamationTriangleIcon aria-hidden="true" />{failedCount} failed</>
                  : <><CheckBadgeIcon aria-hidden="true" />All thumbnails ready</>}
            </span>
            <button
              type="button"
              className={styles.iconButton}
              onClick={toggleTheme}
              aria-pressed={theme === 'dark'}
            >
              {theme === 'dark' ? <SunIcon aria-hidden="true" /> : <MoonIcon aria-hidden="true" />}
              <span className="sr-only">
                Switch to {theme === 'dark' ? 'light' : 'dark'} theme
              </span>
            </button>
          </div>
        </header>

        <main id="main">
          <div className={styles.hero}>
            <section className={styles.intro} aria-labelledby="intro-title">
              <h1 className={styles.introTitle} id="intro-title">Product photos</h1>
              <p className={styles.introLead}>
                Upload studio shots for the spring home &amp; lifestyle catalog. Originals land in Blob Storage
                and a queue-triggered worker renders storefront thumbnails scaled to fit within 300&times;300.
              </p>
              <ol className={styles.pipeline} aria-label="Processing pipeline">
                {pipeline.map(({ label, icon: Icon }) => (
                  <li key={label}><Icon aria-hidden="true" />{label}</li>
                ))}
              </ol>
            </section>

            <button
              type="button"
              className={`${styles.dropzone} ${isDragging ? styles.dragging : ''}`}
              onDragEnter={handleDragEnter}
              onDragOver={handleDragOver}
              onDragLeave={handleDragLeave}
              onDrop={handleDrop}
              onClick={() => fileInputRef.current?.click()}
              aria-label="Upload an image. Drop a file here or activate to browse."
            >
              {uploading ? (
                <div className={styles.progress}>
                  <div
                    className={styles.progressTrack}
                    role="progressbar"
                    aria-valuenow={uploadProgress}
                    aria-valuemin={0}
                    aria-valuemax={100}
                    aria-label="Upload progress"
                  >
                    <div className={styles.progressFill} style={{ transform: `scaleX(${uploadProgress / 100})` }} />
                  </div>
                  <p className={styles.progressLabel}>Uploading… {uploadProgress}%</p>
                </div>
              ) : (
                <>
                  <span className={styles.dropIcon} aria-hidden="true">
                    <ArrowUpTrayIcon />
                  </span>
                  <span className={styles.dropTitle}>Drop a product photo, or click to browse</span>
                  <span className={styles.dropHint}>JPG, PNG, GIF or WebP · up to 10&nbsp;MB</span>
                </>
              )}
            </button>
          </div>

          <input
            ref={fileInputRef}
            id="file-input"
            type="file"
            accept="image/*"
            aria-label="Choose an image to upload"
            onChange={(e) => handleFileSelect(e.target.files)}
            className="sr-only"
            tabIndex={-1}
          />

          {errorMessage && (
            <div className={`${styles.banner} ${styles.bannerError}`} role="alert">
              <ExclamationCircleIcon aria-hidden="true" />
              <span>{errorMessage}</span>
            </div>
          )}

          <div className="sr-only" aria-live="polite">{statusMessage}</div>

          <div className={styles.libraryHeader}>
            <h2 className={styles.libraryTitle}>Catalog photos</h2>
            {images.length > 0 && (
              <dl className={styles.stats}>
                <div className={styles.stat}>
                  <dt>Photos</dt>
                  <dd>{images.length}</dd>
                </div>
                <div className={styles.stat}>
                  <dt>Thumbnails ready</dt>
                  <dd>{readyCount}</dd>
                </div>
                <div className={`${styles.stat} ${processingCount > 0 ? styles.statActive : ''}`}>
                  <dt>In queue</dt>
                  <dd>{processingCount}</dd>
                </div>
                {failedCount > 0 && (
                  <div className={`${styles.stat} ${styles.statFailed}`}>
                    <dt>Failed</dt>
                    <dd>{failedCount}</dd>
                  </div>
                )}
              </dl>
            )}
          </div>

          {images.length === 0 && !uploading ? (
            <div className={styles.emptyState}>
              <span className={styles.emptyIcon} aria-hidden="true">
                <PhotoIcon />
              </span>
              <p className={styles.emptyTitle}>No product photos yet</p>
              <p>Upload a photo, or run <strong>Upload sample photos</strong> on the api resource in the Aspire dashboard.</p>
            </div>
          ) : (
            <ul className={styles.grid}>
              {images.map(image => (
                <li key={image.id} className={styles.card}>
                  <button
                    type="button"
                    className={styles.thumb}
                    onClick={() => image.thumbnailStatus === 'ready' && openLightbox(image)}
                    disabled={image.thumbnailStatus !== 'ready'}
                    aria-label={
                      image.thumbnailStatus === 'ready'
                        ? `View ${image.fileName} full size`
                        : image.thumbnailStatus === 'failed'
                          ? `${image.fileName}, thumbnail failed. Run Reprocess all thumbnails in the Aspire dashboard to retry.`
                          : `${image.fileName}, thumbnail processing`
                    }
                  >
                    {image.thumbnailStatus === 'ready' ? (
                      <>
                        <img src={`/api/images/${image.id}/thumbnail`} alt={productName(image.fileName)} />
                        <span className={styles.thumbBadge}>
                          <CheckBadgeIcon aria-hidden="true" />
                          Ready
                        </span>
                      </>
                    ) : image.thumbnailStatus === 'failed' ? (
                      <div className={`${styles.processing} ${styles.failed}`}>
                        <ExclamationTriangleIcon aria-hidden="true" />
                        <span>Thumbnail failed</span>
                        <span className={styles.failedHint}>
                          Run <strong>Reprocess all thumbnails</strong> in the Aspire dashboard to retry
                        </span>
                      </div>
                    ) : (
                      <div className={styles.processing}>
                        <span className={styles.spinner} aria-hidden="true" />
                        <span><ClockIcon aria-hidden="true" style={{ width: 14, height: 14, verticalAlign: '-2px' }} /> Processing…</span>
                      </div>
                    )}
                  </button>
                  <div className={styles.cardActions}>
                    <button
                      type="button"
                      className={`${styles.actionBtn} ${styles.deleteBtn}`}
                      onClick={() => handleDelete(image.id)}
                      title="Delete photo"
                    >
                      <TrashIcon aria-hidden="true" />
                      <span className="sr-only">Delete {image.fileName}</span>
                    </button>
                  </div>
                  <div className={styles.cardBody}>
                    <div className={styles.cardText}>
                      <p className={styles.productName} title={productName(image.fileName)}>{productName(image.fileName)}</p>
                      <p className={styles.fileMeta} title={image.fileName}>
                        {formatLabel(image.contentType)} · {formatFileSize(image.size)}
                        <span className={styles.fileTime}> · {timeAgo(image.uploadedAt)}</span>
                      </p>
                    </div>
                  </div>
                </li>
              ))}
            </ul>
          )}

          <footer className={styles.footer}>
            <p>
              <strong>Lumina</strong> — an Aspire sample. Azure Blob Storage, Storage Queues,
              Azure SQL and event-triggered Container Apps Jobs.
            </p>
          </footer>
        </main>
      </div>

      {selectedImage && (
        <div
          className={styles.modalOverlay}
          onClick={closeLightbox}
          role="dialog"
          aria-modal="true"
          aria-label={`${selectedImage.fileName}, full size preview`}
        >
          <div className={styles.modal} onClick={(e) => e.stopPropagation()}>
            <button
              type="button"
              className={styles.modalClose}
              onClick={closeLightbox}
              ref={closeButtonRef}
            >
              <XMarkIcon aria-hidden="true" />
              <span className="sr-only">Close preview</span>
            </button>
            <img src={`/api/images/${selectedImage.id}/blob`} alt={selectedImage.fileName} />
            <div className={styles.modalInfo}>
              <p className={styles.productName}>{productName(selectedImage.fileName)}</p>
              <p className={styles.fileMeta}>{selectedImage.fileName} · {formatLabel(selectedImage.contentType)} · {formatFileSize(selectedImage.size)}</p>
            </div>
          </div>
        </div>
      )}
    </>
  )
}

export default App
