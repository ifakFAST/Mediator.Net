<template>
  <div class="geomap-widget">
    <div
      :id="theID"
      style="min-height: 100px"
      :style="{ height: theHeight }"
      @contextmenu="onContextMenu"
    ></div>

    <v-menu
      v-model="contextMenu.show"
      :target="[contextMenu.clientX, contextMenu.clientY]"
    >
      <v-list>
        <v-list-item
          v-if="canUpdateConfig"
          @click="onConfigureMap"
        >
          <v-list-item-title>Configure Map...</v-list-item-title>
        </v-list-item>
        <v-list-item
          v-if="canUpdateConfig"
          @click="onConfigureLayers"
        >
          <v-list-item-title>Configure Layers...</v-list-item-title>
        </v-list-item>
      </v-list>
    </v-menu>

    <GeoMapConfigDlgMap
      ref="dlgMapConfig"
      :backend-async="backendAsync"
      :configuration="config"
    />
    <GeoMapConfigDlgLayers
      ref="dlgLayersConfig"
      :backend-async="backendAsync"
      :configuration="config"
    />
    <GeoMapHtmlDialog ref="htmlDialog" />
  </div>
</template>

<script setup lang="ts">
import { ref, computed, watch, onMounted, onBeforeUnmount, nextTick } from 'vue'
import type { TimeRange } from '../../utils'
import type * as fast from '../../fast_types'
import * as model from '../model'

import * as L from 'leaflet'
import 'leaflet-groupedlayercontrol'
import markerIcon2xUrl from 'leaflet/dist/images/marker-icon-2x.png'
import markerIconUrl from 'leaflet/dist/images/marker-icon.png'
import markerShadowUrl from 'leaflet/dist/images/marker-shadow.png'
import type { Feature, GeoJsonObject, GeoJsonTypes, BBox } from 'geojson'
import {
  type GeoMapConfig,
  type NamedLayerType,
  type GeoLayerType,
  type StaticLayer,
  type ColorMapRange as ConfigColorMapRange,
} from './GeoMapConfigTypes'
import { replacePlaceholders, type PlaceholderFunction } from './GeoMapPlaceholders'
import {
  type GeoTiffMosaic,
  type CustomDrawFunction,
  validateMosaic,
  getUsedSourceUrls,
  loadGeoRasterFromUrl,
  createMosaicDrawFunction,
} from './GeoMapMosaic'
import GeoMapConfigDlgMap from './GeoMapConfigDlgMap.vue'
import GeoMapConfigDlgLayers from './GeoMapConfigDlgLayers.vue'
import GeoMapHtmlDialog from './GeoMapHtmlDialog.vue'
// Global variables for georaster packages - loaded via script tags
declare const parseGeoraster: (data: ArrayBuffer | Blob | string) => Promise<any>

interface GeoRasterLayerOptions {
  georaster?: any
  georasters?: any[] // several georasters with identical geometry, values of all bands are concatenated
  opacity?: number
  zIndex?: number
  pixelValuesToColorFn?: (values: number[]) => string | null
  customDrawFunction?: CustomDrawFunction
  resolution?: number
}

interface GeoRasterLayerConstructor {
  new (options: GeoRasterLayerOptions): L.GridLayer
}

declare const GeoRasterLayer: GeoRasterLayerConstructor

// GeoRasterLayer draws tiles asynchronously (setTimeout). For URL (COG) sources, getRasters uses getMap(),
// which is null if the layer was removed from the map in the meantime (e.g. replaced by the next frame or a reload)
// and then throws "e.getMap() is null". Skip the tile in that case (getRasters returning null is handled by the library).
let safeGeoRasterLayerClass: GeoRasterLayerConstructor | null = null
const getGeoRasterLayerClass = (): GeoRasterLayerConstructor => {
  if (!safeGeoRasterLayerClass) {
    const Base: any = GeoRasterLayer
    safeGeoRasterLayerClass = Base.extend({
      getRasters(this: any, options: unknown) {
        if (!this.getMap()) {
          return Promise.resolve(null)
        }
        return Base.prototype.getRasters.call(this, options)
      },
    }) as GeoRasterLayerConstructor
  }
  return safeGeoRasterLayerClass
}

//import parseGeoraster from 'georaster'
//import GeoRasterLayer from 'georaster-layer-for-leaflet'

import 'leaflet/dist/leaflet.css'
import 'leaflet-groupedlayercontrol/src/leaflet.groupedlayercontrol.css'

interface GeoTiffColorMapRange {
  start: number // inclusive
  end: number // exclusive
  color: string
}

type ColorMapRangeInput = GeoTiffColorMapRange | ConfigColorMapRange

interface GeoJsonObj {
  type: GeoJsonTypes // copied from GeoJsonObject
  bbox?: BBox // copied from GeoJsonObject
  setVariableValues?: Record<string, string>
  setWidgetTitleVarValues?: Record<string, string>
}

interface GeoJsonUrl {
  type: 'GeoJsonUrl'
  url: string
  placeholderValues?: Record<string, unknown> // values for ${name} placeholders in string values of the loaded GeoJSON
  setVariableValues?: Record<string, string>
  setWidgetTitleVarValues?: Record<string, string>
}

interface GeoTiffUrl {
  type: 'GeoTiffUrl'
  url: string
  cog?: boolean // if true, the file is a Cloud Optimized GeoTIFF that is streamed via HTTP range requests instead of being downloaded completely
  setVariableValues?: Record<string, string>
  setWidgetTitleVarValues?: Record<string, string>
  opacity?: number
  colorMap?: GeoTiffColorMapRange[]
  scale?: number
}

// Extend types to handle both direct layers and layer groups
type GeoLayer = L.GeoJSON | L.LayerGroup

interface GeoContentFrame {
  setVariableValues?: Record<string, string>
  setWidgetTitleVarValues?: Record<string, string>
}

// Types for frame animation
interface GeoJsonFrame extends GeoContentFrame {
  data: GeoJsonObject
}

interface GeoTiffFrame extends GeoContentFrame {
  georaster?: any // Type from parseGeoraster
  georasters?: any[] // GeoTiffMosaic: the used sources (empty if no cell is shown)
  customDrawFunction?: CustomDrawFunction // GeoTiffMosaic: selects the source per pixel
  opacity?: number
  colorMap?: (values: number[]) => string | null
}

function normalizeColorMapRange(range: ColorMapRangeInput): GeoTiffColorMapRange {
  const lowerCaseRange = range as Partial<GeoTiffColorMapRange>
  const configRange = range as Partial<ConfigColorMapRange>
  return {
    start: lowerCaseRange.start ?? configRange.Start ?? 0,
    end: lowerCaseRange.end ?? configRange.End ?? 0,
    color: lowerCaseRange.color ?? configRange.Color ?? '',
  }
}

function createColorMapper(colorRanges?: ColorMapRangeInput[], scale?: number): ((values: number[]) => string | null) | undefined {
  if (!colorRanges || colorRanges.length === 0) {
    return undefined
  }
  const ranges = colorRanges
    .map(normalizeColorMapRange)
    .filter((range) => Number.isFinite(range.start) && Number.isFinite(range.end) && range.color !== '')
  if (ranges.length === 0) {
    return undefined
  }
  return (values: number[]): string | null => {
    if (!values || values.length === 0) {
      return null
    }
    let value = values[0]
    if (scale) {
      value = value / scale
    }
    for (const range of ranges) {
      if (value >= range.start && value < range.end) {
        return range.color
      }
    }
    return null
  }
}

function getConfiguredColorMap(layer: NamedLayerType): ColorMapRangeInput[] | undefined {
  const configuredColorMap = layer.ColorMap ?? (layer as any).colorMap
  return configuredColorMap && configuredColorMap.length > 0 ? configuredColorMap : undefined
}

// Functions available in GeoJSON template placeholders (see GeoMapPlaceholders.ts), e.g. ${colorMap(rain)}
function createPlaceholderFunctions(layer: NamedLayerType): Record<string, PlaceholderFunction> {
  const functions: Record<string, PlaceholderFunction> = {}
  const mapColor = createColorMapper(getConfiguredColorMap(layer))
  if (mapColor) {
    functions.colorMap = (arg: unknown): string | null => {
      const value = typeof arg === 'number' ? arg : Number(arg)
      return Number.isFinite(value) ? mapColor([value]) : null
    }
  }
  return functions
}

function getConfiguredOpacity(layer: NamedLayerType): number | undefined {
  const configuredOpacity = layer.Opacity ?? (layer as any).opacity
  return typeof configuredOpacity === 'number' && Number.isFinite(configuredOpacity) ? configuredOpacity : undefined
}

interface AnimationController {
  isRunning: boolean
  currentIndex: number
  lastFrameTime: number
  isPaused: boolean
}

Object.assign(L.Icon.Default.prototype.options, {
  iconRetinaUrl: markerIcon2xUrl,
  iconUrl: markerIconUrl,
  shadowUrl: markerShadowUrl,
})

// Props
interface Props {
  id?: string
  width?: string
  height?: string
  config?: GeoMapConfig
  backendAsync: (request: string, parameters: object, responseType?: 'text' | 'blob') => Promise<any>
  eventName?: string
  eventPayload?: object
  timeRange?: TimeRange
  resize?: number
  dateWindow?: number[] | null
  configVariables?: model.ConfigVariableValues
  setConfigVariableValues: (variableValues: Record<string, string>) => void
  setWidgetTitleVarValues: (variableValues: Record<string, string>) => void
}

const props = withDefaults(defineProps<Props>(), {
  id: '',
  width: '',
  height: '',
  config: () => ({}) as GeoMapConfig,
  eventName: '',
  eventPayload: () => ({}),
  timeRange: () => ({}) as TimeRange,
  resize: 0,
  dateWindow: null,
  configVariables: () => ({}) as model.ConfigVariableValues,
})

const uid = ref(Date.now().toString() + Math.random().toString(36).substr(2, 9))
const map = ref<L.Map | null>(null)
const baseMaps = ref<Record<string, L.Layer>>({})
const staticLayers = ref<{ [key: string]: GeoLayer }>({})
const mainLayers = ref<{ [key: string]: GeoLayer }>({})
const optionalLayers = ref<{ [key: string]: GeoLayer }>({})
const stringWithVarResolvedMap = ref<Map<string, string>>(new Map())
const resolvedCenter = ref('')
const activeRequests = ref<Map<string, AbortController>>(new Map())
const layersWithSetVariableValues = ref<Map<string, Record<string, string>>>(new Map())
const layersWithSetWidgetTitleVarValues = ref<Map<string, Record<string, string>>>(new Map())

// Animation properties
const animationControllers = ref<Map<string, AnimationController>>(new Map())
const geoContentFrames = ref<Map<string, GeoContentFrame[]>>(new Map())
const globalPaused = ref(false)

const contextMenu = ref({
  show: false,
  clientX: 0,
  clientY: 0,
})
const canUpdateConfig = ref(false)
const playPauseControl = ref<L.Control | null>(null)

// Template refs
const dlgMapConfig = ref<InstanceType<typeof GeoMapConfigDlgMap> | null>(null)
const dlgLayersConfig = ref<InstanceType<typeof GeoMapConfigDlgLayers> | null>(null)
const htmlDialog = ref<InstanceType<typeof GeoMapHtmlDialog> | null>(null)

// Computed
const theID = computed(() => {
  return 'GeoMap_' + uid.value
})

const theHeight = computed(() => {
  if (props.height.trim() === '') {
    return 'auto'
  }
  return props.height
})

// Methods
const initPlayPauseControl = (): void => {
  // Remove any existing control
  if (playPauseControl.value) {
    playPauseControl.value.remove()
    playPauseControl.value = null
  }

  // Create a custom control for play/pause
  // @ts-ignore
  const PlayPauseControl = L.Control.extend({
    options: {
      position: 'bottomright',
    },

    onAdd: (_map: L.Map) => {
      // @ts-ignore
      const container = L.DomUtil.create('div', 'leaflet-bar leaflet-control leaflet-control-custom')
      // @ts-ignore
      const button = L.DomUtil.create('a', '', container)

      button.href = '#'
      button.title = globalPaused.value ? 'Play animation' : 'Pause animation'
      button.innerHTML = globalPaused.value ? '▶' : '⏸'
      button.style.fontSize = '16px'
      button.style.textAlign = 'center'
      button.style.lineHeight = '26px'
      button.style.fontWeight = 'bold'
      button.style.width = '30px'
      button.style.height = '30px'
      button.style.display = 'flex'
      button.style.alignItems = 'center'
      button.style.justifyContent = 'center'

      // @ts-ignore
      L.DomEvent.on(button, 'click', L.DomEvent.stop)
      // @ts-ignore
      L.DomEvent.on(button, 'click', () => {
        toggleGlobalPlayPause()
        button.innerHTML = globalPaused.value ? '▶' : '⏸'
        button.title = globalPaused.value ? 'Play animation' : 'Pause animation'
      })

      // Prevent propagation of mousedown/up events to map
      // @ts-ignore
      L.DomEvent.disableClickPropagation(container)

      return container
    },
  })

  // Only add the control if we have any animatable layers
  const hasAnimatableLayers = hasAnimatableLayersFunc()
  if (hasAnimatableLayers && map.value) {
    const currentMap = map.value as L.Map
    const control = new PlayPauseControl()
    control.addTo(currentMap)
    playPauseControl.value = control
  }
}

const hasAnimatableLayersFunc = (): boolean => {
  // Check if we have any layers with multiple frames
  for (const frames of Array.from(geoContentFrames.value.values())) {
    if (frames.length > 1) {
      return true
    }
  }
  return false
}

const toggleGlobalPlayPause = (): void => {
  globalPaused.value = !globalPaused.value
  // Apply to all active animations
  animationControllers.value.forEach((controller) => {
    controller.isPaused = globalPaused.value
  })
}

const clearMap = (): void => {
  // Stop all animations
  stopAllAnimations()

  // Remove play/pause control
  if (playPauseControl.value) {
    playPauseControl.value.remove()
    playPauseControl.value = null
  }

  if (map.value) {
    map.value.remove()
    map.value = null
  }
  staticLayers.value = {}
  layersWithSetVariableValues.value.clear()
  layersWithSetWidgetTitleVarValues.value.clear()
  geoContentFrames.value.clear()
  props.setWidgetTitleVarValues?.({})
}

const stopAllAnimations = (): void => {
  // Mark all animations as stopped
  animationControllers.value.forEach((controller) => {
    controller.isRunning = false
  })
  animationControllers.value.clear()
}

const getResolvedCenter = (): [number, number] => {
  resolvedCenter.value = model.VariableReplacer.replaceVariables(props.config.MapConfig.Center, props.configVariables?.VarValues)
  const parts = resolvedCenter.value.split(',')
  return [parseFloat(parts[0]), parseFloat(parts[1])]
}

const getBackendUrl = (url: string): string => {
  // return `http://localhost:9999${url}`
  const backend: string = (window.parent as any)['dashboardApp']?.getBackendUrl() || ''
  return backend + url
}

const fetchUrl = async (url: string, opts?: RequestInit): Promise<Response> => {
  return await fetch(getBackendUrl(url), opts)
}

// Streams a Cloud Optimized GeoTIFF via HTTP range requests (parsed georasters are cached by URL)
const loadGeoRasterCOG = (url: string): Promise<any> => {
  // The URL must be absolute: georaster parses the header in a web worker created from a blob: URL,
  // where relative URLs (e.g. /WebAssets/...) cannot be resolved.
  const absoluteUrl = new URL(getBackendUrl(url), window.location.href).href
  return loadGeoRasterFromUrl(absoluteUrl, async (theUrl) => {
    const georaster = await parseGeoraster(theUrl)
    const hasGeometry = ['xmin', 'ymax', 'pixelWidth', 'pixelHeight', 'width', 'height'].every((key) => Number.isFinite(georaster?.[key]))
    if (!hasGeometry || georaster.projection === undefined) {
      throw new Error(`Failed to read GeoTIFF header from ${theUrl}`)
    }
    return georaster
  })
}

const initMap = async (): Promise<void> => {
  clearMap()

  const config: GeoMapConfig = props.config

  globalPaused.value = !config.MapConfig.AutoPlayLoop

  const mapOptions: L.MapOptions = {
    center: getResolvedCenter(),
    zoom: config.MapConfig.ZoomDefault,
    zoomControl: true,
    zoomSnap: 0.1,
    zoomDelta: 0.5,
  }

  const currentMap = L.map(theID.value, mapOptions)
  map.value = currentMap
  currentMap.on('layeradd', onLayerAdd)
  currentMap.on('layerremove', onLayerRemove)

  baseMaps.value = {}
  let isFirstBaseLayer = true
  for (const tileLayer of config.TileLayers) {
    const layer = L.tileLayer(tileLayer.Url, {
      attribution: tileLayer.Attribution,
      minZoom: tileLayer.MinZoom,
      maxZoom: tileLayer.MaxZoom,
    })
    baseMaps.value[tileLayer.Name] = layer
    if (isFirstBaseLayer) {
      layer.addTo(currentMap)
      isFirstBaseLayer = false
    }
  }

  // Load static layers (between tile layers and main/optional layers)
  staticLayers.value = {}
  for (const staticLayer of config.StaticLayers) {
    const layer = await loadStaticLayer(staticLayer)
    if (layer) {
      staticLayers.value[staticLayer.Name] = layer
      if (staticLayer.IsSelected) {
        layer.addTo(currentMap)
      }
    }
  }

  mainLayers.value = {}
  let isFirstMainLayer = true
  for (const mainLayer of config.MainLayers) {
    const layer = createLayer(mainLayer)
    mainLayers.value[mainLayer.Name] = layer
    if (isFirstMainLayer) {
      layer.addTo(currentMap)
      isFirstMainLayer = false
    }
  }

  optionalLayers.value = {}
  for (const optionalLayer of config.OptionalLayers) {
    const layer = createLayer(optionalLayer)
    optionalLayers.value[optionalLayer.Name] = layer
    if (optionalLayer.IsSelected) {
      layer.addTo(currentMap)
    }
  }

  const hasSeveralBaseMaps = Object.keys(baseMaps.value).length > 1
  const hasSeveralMainLayers = Object.keys(mainLayers.value).length > 1
  const hasOptionalLayers = Object.keys(optionalLayers.value).length > 0
  const hasStaticLayers = Object.keys(staticLayers.value).length > 0

  // Only add the control if there's something to select
  if (hasSeveralBaseMaps || hasSeveralMainLayers || hasOptionalLayers || hasStaticLayers) {
    const MainLabel = config.MapConfig.MainGroupLabel
    const OptionalLabel = config.MapConfig.OptionalGroupLabel

    const groupedOverlays: Record<string, Record<string, GeoLayer>> = {
      Static: staticLayers.value,
      [MainLabel]: mainLayers.value,
      [OptionalLabel]: optionalLayers.value,
    }

    const hasSeveralMainLayersCheck = Object.keys(mainLayers.value).length > 1
    if (!hasSeveralMainLayersCheck) {
      delete groupedOverlays[MainLabel]
    }

    if (!hasStaticLayers) {
      delete groupedOverlays['Static']
    }

    const options: L.GroupedLayersOptions = {
      exclusiveGroups: hasSeveralMainLayersCheck ? [MainLabel] : [],
      groupCheckboxes: false,
    }

    const control = L.control.groupedLayers(baseMaps.value, groupedOverlays, options)

    control.addTo(currentMap)
  } else {
    if (Object.keys(baseMaps.value).length > 0) {
      const singleBaseMap = Object.values(baseMaps.value)[0]
      singleBaseMap.addTo(currentMap)
    }

    if (Object.keys(mainLayers.value).length > 0) {
      const singleMainLayer = Object.values(mainLayers.value)[0]
      singleMainLayer.addTo(currentMap)
    }
  }

  await loadLayers()

  if (props.config.LegendConfig && props.config.LegendConfig.File && props.config.LegendConfig.File.length > 0) {
    const url = '/WebAssets/' + props.config.LegendConfig.File
    const width = props.config.LegendConfig.Width
    const height = props.config.LegendConfig.Height

    // fetch the legend image:
    const response = await fetchUrl(url)
    if (response.ok) {
      const blob = await response.blob()
      const imageUrl = URL.createObjectURL(blob)
      const img = document.createElement('img')
      img.src = imageUrl
      img.width = width
      img.height = height
      img.style.position = 'absolute'
      img.style.bottom = '10px'
      img.style.left = '10px'
      img.style.zIndex = '6'
      map.value!.getContainer().appendChild(img)
    }
  }

  // Add play/pause control
  initPlayPauseControl()
}

const createLayer = (layer: NamedLayerType): GeoLayer => {
  if (layer.Type === 'GeoJson' || layer.Type === undefined) {
    return L.geoJSON(null, {
      style: getFeatureStyle,
      onEachFeature: onEachFeature,
      pointToLayer: pointToLayer,
    })
  } else if (layer.Type === 'GeoTiff') {
    // Create a LayerGroup to hold the GeoTiff layer
    return L.layerGroup()
  } else {
    throw new Error('Unknown layer type: ' + layer.Type)
  }
}

const onLayerAdd = (e: L.LayerEvent): void => {
  // Find the layer name
  let layerName: string | null = null
  for (const [name, layer] of Object.entries(mainLayers.value)) {
    if (layer === e.layer) {
      layerName = name
      break
    }
  }
  if (!layerName) {
    for (const [name, layer] of Object.entries(optionalLayers.value)) {
      if (layer === e.layer) {
        layerName = name
        break
      }
    }
  }

  if (layerName) {
    // Set any variable values from the layer
    if (layersWithSetVariableValues.value.has(layerName)) {
      const variableValues = layersWithSetVariableValues.value.get(layerName)!
      props.setConfigVariableValues?.(variableValues)
    }

    updateWidgetTitleVarValues()

    // Start animation if this layer has multiple frames
    const hasGeoContentFrames = geoContentFrames.value.has(layerName) && geoContentFrames.value.get(layerName)!.length > 1
    if (hasGeoContentFrames) {
      startLayerAnimation(layerName)
    }
  }
}

const onLayerRemove = (e: L.LayerEvent): void => {
  // Find the layer name
  let layerName: string | null = null
  for (const [name, layer] of Object.entries(mainLayers.value)) {
    if (layer === e.layer) {
      layerName = name
      break
    }
  }
  if (!layerName) {
    for (const [name, layer] of Object.entries(optionalLayers.value)) {
      if (layer === e.layer) {
        layerName = name
        break
      }
    }
  }

  if (layerName) {
    // Stop animation for this layer
    stopLayerAnimation(layerName)
    updateWidgetTitleVarValues()
  }
}

const updateWidgetTitleVarValues = (): void => {
  const currentMap = map.value
  const variableValues: Record<string, string> = {}

  if (currentMap) {
    // Apply active layers in configuration order. Optional layers override main
    // layers, and later entries override earlier entries for duplicate keys.
    const configuredLayers = props.config.MainLayers.concat(props.config.OptionalLayers)
    for (const configuredLayer of configuredLayers) {
      const layer = mainLayers.value[configuredLayer.Name] || optionalLayers.value[configuredLayer.Name]
      if (!layer || !currentMap.hasLayer(layer)) {
        continue
      }

      Object.assign(variableValues, layersWithSetWidgetTitleVarValues.value.get(configuredLayer.Name) ?? {})
    }
  }

  props.setWidgetTitleVarValues?.(variableValues)
}

const loadLayers = async (layers?: NamedLayerType[]): Promise<void> => {
  if (!layers) {
    layers = props.config.MainLayers.concat(props.config.OptionalLayers)
  }

  for (const layer of layers) {
    await loadLayerContent(layer)
    const obj = layer.Variable.Object
    stringWithVarResolvedMap.value.set(obj, model.VariableReplacer.replaceVariables(obj, props.configVariables?.VarValues))
  }
}

const getFeatureStyle = (feature?: Feature): L.PathOptions => {
  if (feature?.properties?.style) {
    return feature.properties.style as L.PathOptions
  }
  return {} as L.PathOptions
}

const pointToLayer = (feature: Feature, latlng: L.LatLng): L.Layer => {
  if (feature?.properties?.markerIcon) {
    const url = feature.properties.markerIcon.url
    const backend: string = (window.parent as any)['dashboardApp']?.getBackendUrl() || ''
    const fullUrl = backend + url
    const width = feature.properties.markerIcon.width
    const height = feature.properties.markerIcon.height
    const anchorX = feature.properties.markerIcon.anchorX
    const anchorY = feature.properties.markerIcon.anchorY
    const theIcon = L.icon({
      iconUrl: fullUrl,
      iconSize: [width, height],
      iconAnchor: [anchorX, anchorY],
    })
    return L.marker(latlng, {
      icon: theIcon,
    })
  }
  return L.marker(latlng)
}

const onEachFeature = (feature: Feature, layer: L.Layer): void => {
  if (feature?.properties?.label) {
    const label = feature.properties.label
    const text: string = label.text
    const direction = label.direction || 'right'
    const offsetX = label.offsetX || 0
    const offsetY = label.offsetY || 0
    const options: L.TooltipOptions = {
      permanent: true,
      direction: direction,
      offset: [offsetX, offsetY],
      className: 'geomap-label',
    }
    layer.bindTooltip(text, options)
    if (label.style && typeof label.style === 'object' && label.style !== null) {
      layer.on('tooltipopen', (event: L.LeafletEvent) => {
        const tooltip = (event as L.LeafletEvent & { tooltip?: L.Tooltip }).tooltip
        const tooltipElement = tooltip?.getElement()
        if (tooltipElement) {
          for (const [key, value] of Object.entries(label.style)) {
            tooltipElement.style.setProperty(key, String(value))
          }
        }
      })
    }
  }

  if (feature?.properties?.tooltip) {
    let tooltip = feature.properties.tooltip
    if (typeof tooltip === 'string') {
      // replace newlines with <br>:
      tooltip = tooltip.replace(/(?:\r\n|\r|\n)/g, '<br>')
    } else if (typeof tooltip === 'object') {
      tooltip = Object.entries(tooltip)
        .map(([key, value]) => `<strong>${key}:</strong> ${value}`)
        .join('<br>')
    } else {
      return
    }

    const options: L.TooltipOptions = {
      permanent: false,
      direction: 'center',
      sticky: false,
      //className: 'geo-feature-tooltip'
    }

    layer.bindTooltip(tooltip, options)
  }

  // Handle htmlDialog property - takes precedence over popup
  if (feature?.properties?.htmlDialog) {
    const htmlDialogData = feature.properties.htmlDialog
    layer.on('click', () => {
      if (htmlDialog.value) {
        htmlDialog.value.open(htmlDialogData)
      }
    })
  } else if (feature?.properties?.popup) {
    let popup = feature.properties.popup
    if (typeof popup === 'string') {
      // replace newlines with <br>:
      popup = popup.replace(/(?:\r\n|\r|\n)/g, '<br>')
    } else if (typeof popup === 'object') {
      popup = Object.entries(popup)
        .map(([key, value]) => `<strong>${key}:</strong> ${value}`)
        .join('<br>')
    } else {
      return
    }

    const options: L.PopupOptions = {
      autoClose: true,
      closeOnClick: true,
      //className: 'geo-feature-popup'
    }

    layer.bindPopup(popup, options)
  }

  if (feature?.properties?.setVariableValues) {
    const setVariableValues: Record<string, string> = feature.properties.setVariableValues
    layer.on('click', () => {
      props.setConfigVariableValues?.(setVariableValues)
    })
  }

  if (feature?.properties?.style?.fillOpacity) {
    const stdOpacity = feature.properties.style.opacity || 1.0
    const stdFillOpacity = feature.properties.style.fillOpacity
    const delta = props.config.MapConfig.MouseOverOpacityDelta || 0.3
    const mouseOverFillOpacity = Math.min(1.0, stdFillOpacity + delta)
    const mouseOverOpacity = Math.min(1.0, stdOpacity + delta)

    layer.on({
      mouseover: (event: L.LeafletEvent) => {
        const target = event.target as L.Path
        target.setStyle({
          fillOpacity: mouseOverFillOpacity,
          opacity: mouseOverOpacity,
        })
      },
      mouseout: (event: L.LeafletEvent) => {
        const target = event.target as L.Path
        target.setStyle({
          fillOpacity: stdFillOpacity,
          opacity: stdOpacity,
        })
      },
    })
  }
}

const loadGeoRasterModules = async (): Promise<void> => {
  // Check if already loaded
  if (typeof parseGeoraster !== 'undefined' && typeof GeoRasterLayer !== 'undefined') {
    return
  }

  // Dynamic loading utility
  const loadScript = (src: string): Promise<void> => {
    return new Promise((resolve, reject) => {
      if (document.querySelector(`script[src="${src}"]`)) {
        resolve()
        return
      }

      const script = document.createElement('script')
      script.src = src
      script.onload = () => resolve()
      script.onerror = () => reject(new Error(`Failed to load ${src}`))
      document.head.appendChild(script)
    })
  }

  // Load both libraries
  await Promise.all([
    loadScript('App/js/georaster.browser.bundle.js'),
    loadScript('App/js/georaster-layer-for-leaflet.min.js'),
  ])

  // Wait for globals to be available
  while (typeof parseGeoraster === 'undefined' || typeof GeoRasterLayer === 'undefined') {
    await new Promise((resolve) => setTimeout(resolve, 10))
  }
}

const loadStaticLayer = async (staticLayer: StaticLayer): Promise<GeoLayer | null> => {
  const url = '/WebAssets/' + staticLayer.FileName
  const extension = staticLayer.FileName.toLowerCase()

  try {
    if (extension.endsWith('.geojson') || extension.endsWith('.json')) {
      // Load as GeoJSON
      const response = await fetchUrl(url)
      if (!response.ok) {
        throw new Error(`Failed to load static GeoJSON: ${response.statusText}`)
      }
      const geoJsonData = await response.json()
      return L.geoJSON(geoJsonData, {
        style: getFeatureStyle,
        onEachFeature: onEachFeature,
        pointToLayer: pointToLayer,
      })
    } else if (extension.endsWith('.tif') || extension.endsWith('.tiff')) {
      // Load as GeoTiff
      await loadGeoRasterModules()
      const response = await fetchUrl(url)
      if (!response.ok) {
        throw new Error(`Failed to load static GeoTiff: ${response.statusText}`)
      }
      const arrayBuffer = await response.arrayBuffer()
      const georaster = await parseGeoraster(arrayBuffer)

      const geoRasterLayer = new (getGeoRasterLayerClass())({
        georaster,
        opacity: 0.9,
        zIndex: 3, // Between tiles (1-2) and main/optional layers (4+)
        resolution: props.config.MapConfig.GeoTiffResolution,
      })

      return L.layerGroup([geoRasterLayer])
    } else {
      console.warn(`Unsupported static layer file type: ${staticLayer.FileName}`)
      return null
    }
  } catch (error: any) {
    console.error(`Failed to load static layer ${staticLayer.Name}: ${error.message}`)
    return null
  }
}

const loadLayerContent = async (layerObj: NamedLayerType): Promise<void> => {
  const layerName = layerObj.Name
  const layer: GeoLayer = mainLayers.value[layerName] || optionalLayers.value[layerName]
  const variable: fast.VariableRef = layerObj.Variable
  const layerType: GeoLayerType = layerObj.Type
  const frameCount = layerObj.FrameCount || 1

  if (!layer) {
    console.error(`Layer ${layerName} not found in map layers`)
    return
  }

  stopLayerAnimation(layerName)

  if (activeRequests.value.has(layerName)) {
    activeRequests.value.get(layerName)!.abort()
    activeRequests.value.delete(layerName)
  }

  const abortController = new AbortController()
  activeRequests.value.set(layerName, abortController)

  try {
    geoContentFrames.value.delete(layerName)
    layersWithSetWidgetTitleVarValues.value.delete(layerName)
    if (map.value!.hasLayer(layer)) {
      updateWidgetTitleVarValues()
    }

    const dataArray: GeoJsonObj[] | GeoJsonUrl[] | GeoTiffUrl[] | GeoTiffMosaic[] = await props.backendAsync!('GetGeoData', {
      variable: variable,
      timeRange: props.timeRange,
      frameCount: frameCount,
      configVars: props.configVariables?.VarValues || {},
    })

    if (abortController.signal.aborted) {
      console.info(`Request for layer ${layerName} was aborted after backendAsync`)
      return
    }

    if (!Array.isArray(dataArray) || dataArray.length === 0) {
      throw new Error(`Received empty or invalid data for layer ${layerName}`)
    }

    // Process based on data type of first frame
    const firstItem = dataArray[0]

    if (firstItem.type === 'GeoTiffUrl') {
      // Handle GeoTiff URL data
      if (layerType === 'GeoJson') {
        throw new Error('Expected GeoJson data, but got GeoTiff data')
      }

      // Load georaster modules only when needed for GeoTiff
      await loadGeoRasterModules()

      const frames: GeoTiffFrame[] = []
      const configuredColorMap = getConfiguredColorMap(layerObj)
      const configuredOpacity = getConfiguredOpacity(layerObj)

      for (const geoTiffUrl of dataArray as GeoTiffUrl[]) {
        if (abortController.signal.aborted) {
          return
        }

        try {
          let georaster: any
          if (geoTiffUrl.cog) {
            const loadStartTime = performance.now()
            georaster = await loadGeoRasterCOG(geoTiffUrl.url)
            console.info(`Loaded COG GeoTiff frame header in ${performance.now() - loadStartTime}ms`)
          } else {
            const fetchStartTime = performance.now()
            const response = await fetchUrl(geoTiffUrl.url, {
              signal: abortController.signal,
            })
            const fetchEndTime = performance.now()

            if (abortController.signal.aborted) {
              return
            }

            if (!response.ok) {
              throw new Error(`Failed to load GeoTiff data: ${response.statusText}`)
            }

            const arrayBufferStartTime = performance.now()
            const arrayBuffer = await response.arrayBuffer()
            const arrayBufferEndTime = performance.now()

            if (abortController.signal.aborted) {
              return
            }

            const parseStartTime = performance.now()
            georaster = await parseGeoraster(arrayBuffer)
            const parseEndTime = performance.now()

            console.info(
              `Loaded GeoTiff frame: fetched in ${fetchEndTime - fetchStartTime}ms, arrayBuffer in ${arrayBufferEndTime - arrayBufferStartTime}ms, parsed in ${parseEndTime - parseStartTime}ms`,
            )
          }

          if (abortController.signal.aborted) {
            return
          }

          frames.push({
            georaster,
            opacity: configuredOpacity ?? geoTiffUrl.opacity ?? 0.9,
            colorMap: createColorMapper(configuredColorMap ?? geoTiffUrl.colorMap, geoTiffUrl.scale),
            setVariableValues: geoTiffUrl.setVariableValues,
            setWidgetTitleVarValues: geoTiffUrl.setWidgetTitleVarValues,
          })
        } catch (error: any) {
          console.error(`Failed to load GeoTiff frame: ${error.message}`)
        }
      }

      showLoadedFrames(layerName, layer, frames, 'GeoTiff')
    } else if (firstItem.type === 'GeoTiffMosaic') {
      // Handle GeoTiff mosaic data (composed from several Cloud Optimized GeoTIFFs, see GeoMapMosaic.ts)
      if (layerType === 'GeoJson') {
        throw new Error('Expected GeoJson data, but got GeoTiffMosaic data')
      }

      await loadGeoRasterModules()

      const frames: GeoTiffFrame[] = []
      const configuredColorMap = getConfiguredColorMap(layerObj)
      const configuredOpacity = getConfiguredOpacity(layerObj)

      for (const mosaic of dataArray as GeoTiffMosaic[]) {
        if (abortController.signal.aborted) {
          return
        }

        try {
          const frame = await loadMosaicFrame(mosaic, configuredColorMap, configuredOpacity)
          if (abortController.signal.aborted) {
            return
          }
          frames.push(frame)
        } catch (error: any) {
          console.error(`Failed to load GeoTiffMosaic frame: ${error.message}`)
        }
      }

      showLoadedFrames(layerName, layer, frames, 'GeoTiffMosaic')
    } else if (firstItem.type === 'GeoJsonUrl') {
      // Handle GeoJSON URL data
      if (layerType === 'GeoTiff') {
        throw new Error('Expected GeoTiff data, but got GeoJson data')
      }

      const frames: GeoJsonFrame[] = []
      const placeholderFunctions = createPlaceholderFunctions(layerObj)

      for (const geoJsonUrl of dataArray as GeoJsonUrl[]) {
        if (abortController.signal.aborted) {
          return
        }

        try {
          const fetchStartTime = performance.now()
          const response = await fetchUrl(geoJsonUrl.url, {
            signal: abortController.signal,
          })
          const fetchEndTime = performance.now()

          if (abortController.signal.aborted) {
            return
          }

          if (!response.ok) {
            throw new Error(`Failed to load GeoJSON data: ${response.statusText}`)
          }

          const jsonStartTime = performance.now()
          let geoJsonData = await response.json()
          const jsonEndTime = performance.now()

          if (abortController.signal.aborted) {
            return
          }

          const placeholderValues = geoJsonUrl.placeholderValues
          if (placeholderValues && Object.keys(placeholderValues).length > 0) {
            geoJsonData = replacePlaceholders(geoJsonData, placeholderValues, placeholderFunctions)
          }

          frames.push({
            data: geoJsonData as GeoJsonObject,
            setVariableValues: geoJsonUrl.setVariableValues,
            setWidgetTitleVarValues: geoJsonUrl.setWidgetTitleVarValues,
          })

          console.info(`Loaded GeoJSON frame: fetched in ${fetchEndTime - fetchStartTime}ms, parsed in ${jsonEndTime - jsonStartTime}ms`)
        } catch (error: any) {
          console.error(`Failed to load GeoJSON frame: ${error.message}`)
        }
      }

      showLoadedFrames(layerName, layer, frames, 'GeoJSON')
    } else {
      // Handle direct GeoJSON data
      if (layerType === 'GeoTiff') {
        throw new Error('Expected GeoTiff data, but got GeoJson data')
      }

      const frames: GeoJsonFrame[] = dataArray.map((data) => ({
        data: data as GeoJsonObject,
        setVariableValues: (data as GeoJsonObj).setVariableValues,
        setWidgetTitleVarValues: (data as GeoJsonObj).setWidgetTitleVarValues,
      }))

      showLoadedFrames(layerName, layer, frames, 'GeoJSON')
    }
  } catch (err: any) {
    // Don't show errors for aborted requests
    if (err.name === 'AbortError') {
      console.info(`Request for layer ${layerName} was aborted via exception`)
    } else {
      console.error(err.message)
      layer.clearLayers()
    }
  } finally {
    // Clean up if this is still the active request
    if (activeRequests.value.get(layerName) === abortController) {
      activeRequests.value.delete(layerName)
    }
  }
}

// Shows the first of the loaded frames and starts the animation if there are several frames
const showLoadedFrames = (layerName: string, layer: GeoLayer, frames: GeoContentFrame[], kind: string): void => {
  if (frames.length === 0) {
    throw new Error(`No valid ${kind} frames loaded for layer ${layerName}`)
  }

  geoContentFrames.value.set(layerName, frames)
  setLayerFrameContent(layer, frames[0])
  setFrameVariables(frames[0], layerName, layer)

  if (frames.length > 1 && map.value!.hasLayer(layer)) {
    startLayerAnimation(layerName)
  }
}

const setLayerFrameContent = (layer: GeoLayer, frame: GeoContentFrame): void => {
  if (layer instanceof L.GeoJSON) {
    setGeoJsonLayerContent(layer, frame as GeoJsonFrame)
  } else {
    setGeoTiffLayerContent(layer, frame as GeoTiffFrame)
  }
}

const loadMosaicFrame = async (
  mosaic: GeoTiffMosaic,
  configuredColorMap: ColorMapRangeInput[] | undefined,
  configuredOpacity: number | undefined,
): Promise<GeoTiffFrame> => {
  if (mosaic.type !== 'GeoTiffMosaic') {
    throw new Error(`Expected GeoTiffMosaic, but got ${mosaic.type}`)
  }
  const validationError = validateMosaic(mosaic)
  if (validationError) {
    throw new Error(validationError)
  }
  const mapColor = createColorMapper(configuredColorMap ?? mosaic.colorMap, mosaic.scale)
  if (!mapColor) {
    throw new Error('GeoTiffMosaic requires a color map (layer ColorMap or colorMap in the value)')
  }

  const loadStartTime = performance.now()
  const urls = getUsedSourceUrls(mosaic)
  const georasters = await Promise.all(urls.map((url) => loadGeoRasterCOG(url)))
  const customDrawFunction = urls.length > 0 ? createMosaicDrawFunction(mosaic, urls, georasters, mapColor) : undefined
  console.info(
    `Loaded GeoTiffMosaic frame with ${mosaic.grid.cells.length} cells and ${urls.length} sources in ${performance.now() - loadStartTime}ms`,
  )

  return {
    georasters,
    customDrawFunction,
    opacity: configuredOpacity ?? mosaic.opacity ?? 0.9,
    setVariableValues: mosaic.setVariableValues,
    setWidgetTitleVarValues: mosaic.setWidgetTitleVarValues,
  }
}

const setFrameVariables = (frame: GeoContentFrame, layerName: string, layer: GeoLayer): void => {
  if (frame.setVariableValues) {
    layersWithSetVariableValues.value.set(layerName, frame.setVariableValues)
    if (map.value!.hasLayer(layer)) {
      props.setConfigVariableValues?.(frame.setVariableValues)
    }
  }

  if (frame.setWidgetTitleVarValues) {
    layersWithSetWidgetTitleVarValues.value.set(layerName, frame.setWidgetTitleVarValues)
  } else {
    layersWithSetWidgetTitleVarValues.value.delete(layerName)
  }

  if (map.value!.hasLayer(layer)) {
    updateWidgetTitleVarValues()
  }
}

const startLayerAnimation = (layerName: string): void => {
  // Clear any existing animation
  stopLayerAnimation(layerName)

  const layer = mainLayers.value[layerName] || optionalLayers.value[layerName]
  if (!layer) return

  const frames = geoContentFrames.value.get(layerName)

  if (!frames || frames.length <= 1) return

  // Create animation controller
  const controller: AnimationController = {
    isRunning: true,
    currentIndex: 0,
    lastFrameTime: 0,
    isPaused: globalPaused.value,
  }
  animationControllers.value.set(layerName, controller)

  animateLayer(layerName, layer, frames, controller)

  if (!playPauseControl.value && hasAnimatableLayersFunc()) {
    initPlayPauseControl()
  }
}

const animateLayer = (layerName: string, layer: GeoLayer, frames: GeoContentFrame[], controller: AnimationController): void => {
  const frameInterval = props.config.MapConfig.FrameDelay

  const animate = (timestamp: number) => {
    if (!controller.isRunning) return

    // Request next frame first to ensure smooth animation
    requestAnimationFrame(animate)

    if (controller.isPaused) return

    // Calculate time since last frame
    const elapsed = controller.lastFrameTime ? timestamp - controller.lastFrameTime : frameInterval

    // Check if it's time to show next frame
    if (elapsed >= frameInterval) {
      // Update last frame time, accounting for any "debt" time
      controller.lastFrameTime = timestamp - (elapsed % frameInterval)

      const frame = frames[controller.currentIndex]

      try {
        // Update the layer with new frame data
        setLayerFrameContent(layer, frame)

        setFrameVariables(frame, layerName, layer)
      } catch (error) {
        console.error(`Error updating frame ${controller.currentIndex} for layer ${layerName}:`, error)
      }

      // Move to next frame
      controller.currentIndex = (controller.currentIndex + 1) % frames.length

      // Handle end of loop pause if needed
      if (controller.currentIndex === 0 && props.config.MapConfig.EndOfLoopPause > 0) {
        controller.isPaused = true
        setTimeout(() => {
          if (controller.isRunning) {
            // Only resume if we're not globally paused
            controller.isPaused = globalPaused.value
            controller.lastFrameTime = 0 // Reset timing
          }
        }, props.config.MapConfig.EndOfLoopPause)
      }
    }
  }

  requestAnimationFrame(animate)
}

const stopLayerAnimation = (layerName: string): void => {
  if (animationControllers.value.has(layerName)) {
    animationControllers.value.get(layerName)!.isRunning = false
    animationControllers.value.delete(layerName)
  }
}

const setGeoTiffLayerContent = (layerGroup: L.LayerGroup, frame: GeoTiffFrame): void => {
  if (frame.georasters && frame.georasters.length === 0) {
    // GeoTiffMosaic frame without any cell to show
    layerGroup.clearLayers()
    return
  }

  const options: GeoRasterLayerOptions = {
    opacity: frame.opacity ?? 0.9,
    zIndex: 5, // Main/optional layers above static layers (z-index 3)
    resolution: props.config.MapConfig.GeoTiffResolution,
  }

  if (frame.georasters) {
    options.georasters = frame.georasters
    options.customDrawFunction = frame.customDrawFunction
    // Not used for drawing when customDrawFunction is set, but required by GeoRasterLayer when combining
    // 4 or more rasters, and it avoids the per tile statistics calculation for single band URL sources:
    options.pixelValuesToColorFn = () => null
  } else {
    options.georaster = frame.georaster
    options.pixelValuesToColorFn = frame.colorMap
  }

  // GeoRasterLayer should be loaded at this point
  if (!GeoRasterLayer) {
    throw new Error('GeoRasterLayer not loaded')
  }

  const nextLayer: L.GridLayer = new (getGeoRasterLayerClass())(options)

  // Get current layers before adding the new one
  const currentLayers = layerGroup.getLayers() as L.Layer[]

  // Add the new layer to the group
  layerGroup.addLayer(nextLayer)

  if (currentLayers.length > 0) {
    if (currentLayers.length > 1) {
      // Clean up all old layers except the most recent one
      for (let i = 0; i < currentLayers.length - 1; i++) {
        layerGroup.removeLayer(currentLayers[i])
      }
    }

    const currentLayer = currentLayers[currentLayers.length - 1] as L.GridLayer

    // GeoRasterLayer emits 'load' after the internal canvas is drawn
    nextLayer.once('load', () => {
      // Fade out the old layer while keeping the new one at full opacity
      crossFade(layerGroup, currentLayer, 0, 200, () => {
        layerGroup.removeLayer(currentLayer)
      })
    })
  }
}

const crossFade = (layerGroup: L.LayerGroup, layer: L.GridLayer, targetOpacity: number, duration: number, done?: () => void): void => {
  const options = layer.options as L.GridLayerOptions

  const start = performance.now()
  const initial = options?.opacity ?? 1.0
  const delta = targetOpacity - initial

  const tick = (now: DOMHighResTimeStamp) => {
    const p = Math.min(1, (now - start) / duration)
    layer.setOpacity(initial + delta * p)
    if (p < 1) {
      requestAnimationFrame(tick)
    } else if (done) {
      done()
    }
  }

  requestAnimationFrame(tick)
}

const setGeoJsonLayerContent = (layer: L.GeoJSON, frame: GeoJsonFrame): void => {
  layer.clearLayers()
  layer.addData(frame.data)
}

const onContextMenu = (e: MouseEvent): void => {
  if (canUpdateConfig.value) {
    e.preventDefault()
    e.stopPropagation()
    contextMenu.value.show = false
    contextMenu.value.clientX = e.clientX
    contextMenu.value.clientY = e.clientY
    nextTick(() => {
      contextMenu.value.show = true
    })
  }
}

const onConfigureMap = async (): Promise<void> => {
  const dlg = dlgMapConfig.value
  if (dlg) {
    const ok = await dlg.showDialog()
    if (ok) {
      await initMap()
    }
  }
}

const onConfigureLayers = async (): Promise<void> => {
  const dlg = dlgLayersConfig.value
  if (dlg) {
    const ok = await dlg.showDialog()
    if (ok) {
      await initMap()
    }
  }
}

// Watchers
// Batch time-range changes and their config-variable resets into one reload.
watch(
  [() => props.timeRange, () => props.configVariables?.VarValues],
  ([timeRange], [oldTimeRange]) => {
    const resolvedCenterNew = model.VariableReplacer.replaceVariables(props.config.MapConfig.Center, props.configVariables?.VarValues)
    if (resolvedCenter.value !== resolvedCenterNew) {
      map.value?.panTo(getResolvedCenter())
    }

    if (timeRange !== oldTimeRange) {
      // Stop all animations before reloading layers. loadLayers() reloads every layer
      // and thereby refreshes stringWithVarResolvedMap for all of them.
      stopAllAnimations()
      loadLayers()
      return
    }

    const resolveMap = stringWithVarResolvedMap.value

    const mainLayersWithVariables = props.config.MainLayers.filter((mainLayer) => {
      const obj = mainLayer.Variable.Object
      const objResolved = model.VariableReplacer.replaceVariables(obj, props.configVariables?.VarValues)
      return !resolveMap.has(obj) || resolveMap.get(obj) !== objResolved
    })

    const optionalLayersWithVariables = props.config.OptionalLayers.filter((optionalLayer) => {
      const obj = optionalLayer.Variable.Object
      const objResolved = model.VariableReplacer.replaceVariables(obj, props.configVariables?.VarValues)
      return !resolveMap.has(obj) || resolveMap.get(obj) !== objResolved
    })

    if (mainLayersWithVariables.length > 0 || optionalLayersWithVariables.length > 0) {
      loadLayers(mainLayersWithVariables.concat(optionalLayersWithVariables))
    }
  },
  { deep: true },
)

watch(
  () => props.eventPayload,
  () => {
    if (props.eventName === 'OnVarChanged') {
      const obj = (props.eventPayload as any)['Object'] as string
      const name = (props.eventPayload as any)['Name'] as string
      const matchesVariable = (layer: NamedLayerType): boolean => {
        const resolvedObject = model.VariableReplacer.replaceVariables(layer.Variable.Object, props.configVariables?.VarValues)
        return resolvedObject === obj && layer.Variable.Name === name
      }
      for (const mainLayer of props.config.MainLayers) {
        if (matchesVariable(mainLayer)) {
          loadLayerContent(mainLayer)
        }
      }
      for (const optionalLayer of props.config.OptionalLayers) {
        if (matchesVariable(optionalLayer)) {
          loadLayerContent(optionalLayer)
        }
      }
    }
  },
)

// Lifecycle
onMounted(() => {
  canUpdateConfig.value = (window.parent as any)['dashboardApp']?.canUpdateViewConfig() ?? false
  initMap()
})

onBeforeUnmount(() => {
  activeRequests.value.forEach((controller) => {
    controller.abort()
  })
  activeRequests.value.clear()

  stopAllAnimations()
  clearMap()
})
</script>

<style>
.geomap-widget .leaflet-zoom-box,
.geomap-widget .leaflet-control,
.geomap-widget .leaflet-top,
.geomap-widget .leaflet-bottom {
  z-index: 8;
}

.geomap-widget .leaflet-pane,
.geomap-widget .leaflet-overlay-pane {
  z-index: 4;
}

.geomap-widget .leaflet-tile-pane,
.geomap-widget .leaflet-map-pane svg {
  z-index: 2;
}

.geomap-widget .leaflet-shadow-pane {
  z-index: 5;
}

.geomap-widget .leaflet-marker-pane {
  z-index: 6;
}

.geomap-widget .leaflet-tooltip-pane,
.geomap-widget .leaflet-popup-pane {
  z-index: 7;
}

.geomap-widget .leaflet-map-pane canvas {
  z-index: 1;
}

.geomap-label {
  position: absolute;
  padding: 0px;
  padding-right: 3px;
  padding-left: 3px;
  background-color: rgb(var(--v-theme-surface));
  border: 1px solid rgb(var(--v-theme-outline));
  border-radius: 3px;
  font-weight: bold;
  color: rgb(var(--v-theme-on-surface));
  line-height: 16px;
  white-space: nowrap;
  -webkit-user-select: none;
  -moz-user-select: none;
  -ms-user-select: none;
  user-select: none;
  pointer-events: none;
  box-shadow: 0 1px 3px rgba(0, 0, 0, 0.4);
}

.geomap-widget .leaflet-control-custom a {
  background-color: rgb(var(--v-theme-surface));
  color: rgb(var(--v-theme-on-surface));
  cursor: pointer;
  border-color: rgb(var(--v-theme-outline));
}

.geomap-widget .leaflet-control-custom a:hover {
  background-color: rgb(var(--v-theme-surface-variant));
}

.geomap-widget .leaflet-bar a {
  background-color: rgb(var(--v-theme-surface));
  color: rgb(var(--v-theme-on-surface));
  border-bottom-color: rgb(var(--v-theme-outline));
}

.geomap-widget .leaflet-bar a:hover,
.geomap-widget .leaflet-bar a:focus,
.geomap-widget .leaflet-bar a.leaflet-disabled {
  background-color: rgb(var(--v-theme-surface-variant));
}

.geomap-widget .leaflet-control-layers,
.geomap-widget .leaflet-control-layers-expanded {
  background: rgb(var(--v-theme-surface));
  color: rgb(var(--v-theme-on-surface));
}

.geomap-widget .leaflet-control-layers-separator {
  border-top-color: rgb(var(--v-theme-outline));
}

.geomap-widget .leaflet-container .leaflet-control-attribution {
  background: rgba(var(--v-theme-surface), 0.92);
  color: rgba(var(--v-theme-on-surface), 0.75);
}

.geomap-widget .leaflet-control-scale-line {
  background: rgba(var(--v-theme-surface), 0.92);
  border-color: rgba(var(--v-theme-on-surface), 0.6);
  color: rgb(var(--v-theme-on-surface));
  text-shadow: none;
}

.geomap-widget .leaflet-popup-content-wrapper,
.geomap-widget .leaflet-popup-tip,
.geomap-widget .leaflet-tooltip,
.geomap-widget .leaflet-div-icon {
  background: rgb(var(--v-theme-surface));
  border-color: rgb(var(--v-theme-outline));
  color: rgb(var(--v-theme-on-surface));
}

.geomap-widget .leaflet-tooltip-top:before {
  border-top-color: rgb(var(--v-theme-surface));
}

.geomap-widget .leaflet-tooltip-bottom:before {
  border-bottom-color: rgb(var(--v-theme-surface));
}

.geomap-widget .leaflet-tooltip-left:before {
  border-left-color: rgb(var(--v-theme-surface));
}

.geomap-widget .leaflet-tooltip-right:before {
  border-right-color: rgb(var(--v-theme-surface));
}
</style>
