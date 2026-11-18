// GeoTiffMosaic: a raster layer composed on the fly from several precalculated GeoTIFF sources.
//
// A coarse, regular selector grid decides per grid cell which source is shown, e.g. for a flood map
// each 500 m cell shows the flood depths of the rain scenario (return period) that matches the cell:
//
// {
//   "type": "GeoTiffMosaic",
//   "sources": { "1": "/WebAssets/flood/mk2_urban_cog.tif", "2": "/WebAssets/flood/mk3_urban_cog.tif" },
//   "grid": { "originX": 396689.39, "originY": 5962938.73, "cellSize": 500, "cells": [[295, 270, 2], [296, 270, 1]] },
//   "band": 0, "opacity": 0.8, "colorMap": [{ "start": 0.05, "end": 0.1, "color": "#a6cee3" }], "scale": 1
// }
//
// - sources: cell value -> URL of a (preferably Cloud Optimized) GeoTIFF. The same URL may be used for several values.
//   All sources must have the same projection, extent and resolution. They are streamed via HTTP range requests.
// - grid: origin is the top-left corner of row 0 / column 0 in the CRS of the sources, rows count downwards (south).
//   cells is a sparse list of [row, col, value]. Cells that are missing or whose value has no source stay empty.
// - band: band index used inside each source (default 0).
// - opacity, colorMap, scale, setVariableValues, setWidgetTitleVarValues: same meaning as for GeoTiffUrl.
//   A color map is required, either in the layer configuration or in the value.

export interface GeoTiffMosaicGrid {
  originX: number
  originY: number
  cellSize: number
  cells: [number, number, number][] // [row, col, value]
}

export interface GeoTiffMosaic {
  type: 'GeoTiffMosaic'
  sources: Record<string, string>
  grid: GeoTiffMosaicGrid
  band?: number
  opacity?: number
  colorMap?: { start: number; end: number; color: string }[]
  scale?: number
  setVariableValues?: Record<string, string>
  setWidgetTitleVarValues?: Record<string, string>
}

// Arguments passed by georaster-layer-for-leaflet to customDrawFunction.
// rasterX and rasterY are full resolution pixel indices in the (common) pixel grid of the sources.
export interface CustomDrawArgs {
  values: number[]
  context: CanvasRenderingContext2D
  x: number
  y: number
  width: number
  height: number
  rasterX: number
  rasterY: number
}

export type CustomDrawFunction = (args: CustomDrawArgs) => void

const isFiniteNumber = (v: unknown): v is number => typeof v === 'number' && Number.isFinite(v)

// Returns an error message if the value is not a valid GeoTiffMosaic, otherwise null.
export function validateMosaic(value: GeoTiffMosaic): string | null {
  if (!value.sources || typeof value.sources !== 'object') {
    return 'GeoTiffMosaic: missing sources'
  }
  for (const [key, url] of Object.entries(value.sources)) {
    if (typeof url !== 'string' || url === '') {
      return `GeoTiffMosaic: invalid URL for source ${key}`
    }
  }
  const grid = value.grid
  if (!grid || !isFiniteNumber(grid.originX) || !isFiniteNumber(grid.originY) || !isFiniteNumber(grid.cellSize) || grid.cellSize <= 0) {
    return 'GeoTiffMosaic: grid requires numeric originX, originY and a positive cellSize'
  }
  if (!Array.isArray(grid.cells)) {
    return 'GeoTiffMosaic: grid.cells must be an array of [row, col, value]'
  }
  for (const cell of grid.cells) {
    if (!Array.isArray(cell) || cell.length < 3 || !Number.isInteger(cell[0]) || !Number.isInteger(cell[1]) || !isFiniteNumber(cell[2])) {
      return `GeoTiffMosaic: invalid cell ${JSON.stringify(cell)}`
    }
  }
  if (value.band !== undefined && (!Number.isInteger(value.band) || value.band < 0)) {
    return 'GeoTiffMosaic: band must be a non-negative integer'
  }
  return null
}

const getSourceUrl = (mosaic: GeoTiffMosaic, cellValue: number): string | undefined => mosaic.sources[String(cellValue)]

// URLs of all sources that are actually referenced by at least one cell (in order of first use)
export function getUsedSourceUrls(mosaic: GeoTiffMosaic): string[] {
  const urls = new Set<string>()
  for (const [, , value] of mosaic.grid.cells) {
    const url = getSourceUrl(mosaic, value)
    if (url) {
      urls.add(url)
    }
  }
  return Array.from(urls)
}

// Parsed georasters are cached by URL, so that frames, reloads and layers share the parsed
// GeoTIFF headers and the block cache of geotiff.js. Failed loads are removed from the cache.
const geoRasterCache = new Map<string, Promise<any>>()

export function loadGeoRasterFromUrl(url: string, parse: (url: string) => Promise<any>): Promise<any> {
  let promise = geoRasterCache.get(url)
  if (!promise) {
    promise = parse(url)
    geoRasterCache.set(url, promise)
    promise.catch(() => {
      if (geoRasterCache.get(url) === promise) {
        geoRasterCache.delete(url)
      }
    })
  }
  return promise
}

const geometryKeys = ['projection', 'xmin', 'ymax', 'pixelWidth', 'pixelHeight', 'width', 'height', 'noDataValue'] as const

// Creates the draw function for one mosaic frame.
// georasters: the loaded georasters for getUsedSourceUrls(mosaic), in the same order.
// Throws if the sources are not compatible.
export function createMosaicDrawFunction(
  mosaic: GeoTiffMosaic,
  urls: string[],
  georasters: any[],
  mapColor: (values: number[]) => string | null,
): CustomDrawFunction {
  const first = georasters[0]
  for (let i = 1; i < georasters.length; i++) {
    for (const key of geometryKeys) {
      if (georasters[i][key] !== first[key]) {
        throw new Error(`GeoTiffMosaic: source ${urls[i]} differs from ${urls[0]} in ${key}`)
      }
    }
  }

  // Index into the values array (all bands of all georasters concatenated) for each source URL:
  const band = mosaic.band ?? 0
  const valueIndexOfUrl = new Map<string, number>()
  let offset = 0
  for (let i = 0; i < georasters.length; i++) {
    const numberOfRasters: number = georasters[i].numberOfRasters ?? 1
    if (band >= numberOfRasters) {
      throw new Error(`GeoTiffMosaic: source ${urls[i]} has no band ${band}`)
    }
    valueIndexOfUrl.set(urls[i], offset + band)
    offset += numberOfRasters
  }

  const lookup = createCellLookup(mosaic, valueIndexOfUrl)

  const { originX, originY, cellSize } = mosaic.grid
  const xmin: number = first.xmin
  const ymax: number = first.ymax
  const pixelWidth: number = first.pixelWidth
  const pixelHeight: number = first.pixelHeight
  const noDataValue: number | undefined = first.noDataValue
  const single: number[] = [0]

  return ({ values, context, x, y, width, height, rasterX, rasterY }: CustomDrawArgs): void => {
    const wx = xmin + (rasterX + 0.5) * pixelWidth
    const wy = ymax - (rasterY + 0.5) * pixelHeight
    const col = Math.floor((wx - originX) / cellSize)
    const row = Math.floor((originY - wy) / cellSize)
    const valueIndex = lookup(row, col)
    if (valueIndex < 0) return
    const value = values[valueIndex]
    if (value === undefined || value === null || value === noDataValue || Number.isNaN(value)) return
    single[0] = value
    const color = mapColor(single)
    if (color) {
      context.fillStyle = color
      context.fillRect(x, y, width, height)
    }
  }
}

const maxDenseLookupSize = 4_000_000

// Returns a function (row, col) => index into values array, or -1 if the cell is empty
function createCellLookup(mosaic: GeoTiffMosaic, valueIndexOfUrl: Map<string, number>): (row: number, col: number) => number {
  const entries: [number, number, number][] = []
  let minRow = Infinity
  let maxRow = -Infinity
  let minCol = Infinity
  let maxCol = -Infinity
  for (const [row, col, value] of mosaic.grid.cells) {
    const url = getSourceUrl(mosaic, value)
    const valueIndex = url === undefined ? undefined : valueIndexOfUrl.get(url)
    if (valueIndex === undefined) continue
    entries.push([row, col, valueIndex])
    minRow = Math.min(minRow, row)
    maxRow = Math.max(maxRow, row)
    minCol = Math.min(minCol, col)
    maxCol = Math.max(maxCol, col)
  }

  if (entries.length === 0) {
    return () => -1
  }

  const rows = maxRow - minRow + 1
  const cols = maxCol - minCol + 1

  if (rows * cols <= maxDenseLookupSize) {
    const dense = new Int16Array(rows * cols).fill(-1)
    for (const [row, col, valueIndex] of entries) {
      dense[(row - minRow) * cols + (col - minCol)] = valueIndex
    }
    return (row: number, col: number): number => {
      if (row < minRow || row > maxRow || col < minCol || col > maxCol) return -1
      return dense[(row - minRow) * cols + (col - minCol)]
    }
  }

  const sparse = new Map<string, number>()
  for (const [row, col, valueIndex] of entries) {
    sparse.set(row + ',' + col, valueIndex)
  }
  return (row: number, col: number): number => sparse.get(row + ',' + col) ?? -1
}
