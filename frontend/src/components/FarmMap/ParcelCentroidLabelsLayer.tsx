import { memo, useEffect, useMemo, useRef, useState } from 'react';
import L from 'leaflet';
import { Marker, useMap } from 'react-leaflet';
import type { ParcelFeatureCollection } from '../../types/farmMap.ts';
import { extractParcelCentroidData } from '../../utils/parcelStyling.ts';
import { calculateParcelMetrics } from '../../utils/parcelTopology.ts';

function ringAreaHa(ring: unknown): number {
  if (!Array.isArray(ring) || ring.length < 3) return 0;
  return calculateParcelMetrics(ring as [number, number][]).areaHa;
}

/**
 * Area in hectares: the stored value, or computed from the outline when none is stored yet
 * (outer rings minus holes, summed over every part of a MultiPolygon). Odd geometry falls back to the stored value.
 */
function resolveAreaHa(storedHa: number, feature: GeoJSON.Feature | null | undefined): number {
  if (storedHa > 0 || !feature?.geometry) return storedHa;
  const geometry = feature.geometry;
  const polygons =
    geometry.type === 'Polygon' ? [geometry.coordinates] : geometry.type === 'MultiPolygon' ? geometry.coordinates : [];
  try {
    const total = polygons.reduce(
      (sum, [outer, ...holes]) => sum + ringAreaHa(outer) - holes.reduce((h, hole) => h + ringAreaHa(hole), 0),
      0,
    );
    return total > 0 ? total : storedHa;
  } catch {
    return storedHa;
  }
}

/** A label needs about this much room; narrower parcels show the dot instead, so labels don't pile up. */
const LABEL_MIN_WIDTH_PX = 120;

/** On-screen width (px) of a parcel's outline at the current zoom; Infinity when it can't be measured. */
function screenWidthPx(map: L.Map, feature: GeoJSON.Feature | null | undefined): number {
  const geometry = feature?.geometry;
  if (!geometry || (geometry.type !== 'Polygon' && geometry.type !== 'MultiPolygon')) return Infinity;
  const outerRings = geometry.type === 'Polygon' ? [geometry.coordinates[0]] : geometry.coordinates.map((polygon) => polygon[0]);
  let minLng = Infinity;
  let maxLng = -Infinity;
  let minLat = Infinity;
  let maxLat = -Infinity;
  for (const ring of outerRings) {
    for (const [lng, lat] of ring ?? []) {
      minLng = Math.min(minLng, lng);
      maxLng = Math.max(maxLng, lng);
      minLat = Math.min(minLat, lat);
      maxLat = Math.max(maxLat, lat);
    }
  }
  if (!Number.isFinite(minLng) || !Number.isFinite(minLat)) return Infinity;
  try {
    const west = map.latLngToContainerPoint([(minLat + maxLat) / 2, minLng]);
    const east = map.latLngToContainerPoint([(minLat + maxLat) / 2, maxLng]);
    return Math.abs(east.x - west.x);
  } catch {
    return Infinity;
  }
}

export interface ParcelCentroidLabelsLayerProps {
  collection: ParcelFeatureCollection;
  selectedParcelId?: string | number | null;
  onParcelSelect?: (feature: GeoJSON.Feature<GeoJSON.Polygon>) => void;
}

function escapeHtml(str: unknown): string {
  return String(str ?? '')
    .replace(/&/g, '&amp;')
    .replace(/</g, '&lt;')
    .replace(/>/g, '&gt;')
    .replace(/"/g, '&quot;')
    .replace(/'/g, '&#039;');
}

/**
 * Child component of MapContainer that renders zoom-responsive micro-badges
 * at polygon geometric centroids in a dedicated z-index: 500 Leaflet pane.
 *
 * Density policy:
 * - Zoom >= 14: Expanded micro-badge (.ag-parcel-tooltip) showing crop color dot,
 *   name • crop, and areaHa • soil texture.
 * - Zoom < 14: Collapsed dot badge (.ag-parcel-dot-badge) indicating spatial parcel center.
 * - A parcel narrower on screen than LABEL_MIN_WIDTH_PX also gets the dot (unless selected),
 *   so neighbouring labels don't overlap on small screens.
 *
 * Memoized: every render replaces all label DOM nodes, and the map container re-renders on each tile load.
 */
export const ParcelCentroidLabelsLayer = memo(function ParcelCentroidLabelsLayer({
  collection,
  selectedParcelId,
  onParcelSelect,
}: ParcelCentroidLabelsLayerProps): React.JSX.Element | null {
  const map = useMap();
  const [zoom, setZoom] = useState(() => map.getZoom());
  const onParcelSelectRef = useRef(onParcelSelect);

  useEffect(() => {
    onParcelSelectRef.current = onParcelSelect;
  }, [onParcelSelect]);

  // Ensure dedicated z-index: 500 pane exists for centroid labels
  if (!map.getPane('parcelCentroidPane')) {
    const pane = map.createPane('parcelCentroidPane');
    pane.style.zIndex = '500';
  }

  useEffect(() => {
    const pane = map.getPane('parcelCentroidPane');
    if (pane) {
      pane.style.zIndex = '500';
    }

    const handleZoomEnd = () => {
      setZoom(map.getZoom());
    };

    map.on('zoomend', handleZoomEnd);
    return () => {
      map.off('zoomend', handleZoomEnd);
    };
  }, [map]);

  const centroidItems = useMemo(() => {
    return extractParcelCentroidData(collection);
  }, [collection]);

  const isExpanded = zoom >= 14;

  const attachDomInteractions = (element?: HTMLElement | null) => {
    if (!element) return;
    L.DomEvent.disableClickPropagation(element);
    L.DomEvent.disableScrollPropagation(element);
  };

  return (
    <>
      {centroidItems.map((item) => {
        if (item.lat === 0 && item.lng === 0) {
          return null;
        }

        const isSelected =
          selectedParcelId !== undefined &&
          selectedParcelId !== null &&
          String(selectedParcelId) === String(item.id);

        const cropColor = isSelected ? item.palette.selected : item.palette.stroke;
        const showLabel =
          isExpanded && (isSelected || screenWidthPx(map, item.feature as GeoJSON.Feature | undefined) >= LABEL_MIN_WIDTH_PX);

        const areaHa = resolveAreaHa(item.areaHa, item.feature as GeoJSON.Feature | undefined);
        const title = item.cropName === 'Unassigned' ? item.name : `${item.name} · ${item.cropName}`;
        const subtitle = item.soilName === 'Unspecified' ? `${areaHa.toFixed(2)} ha` : `${areaHa.toFixed(2)} ha · ${item.soilName}`;

        const html = showLabel
          ? `<div class="ag-parcel-tooltip ${isSelected ? 'ag-parcel-tooltip-selected' : ''}" role="tooltip">` +
            `<div class="ag-parcel-tooltip-header">` +
            `<span class="ag-parcel-crop-dot w-2 h-2 rounded-full inline-block" style="background-color: ${cropColor};"></span>` +
            `<span class="ag-parcel-tooltip-title">${escapeHtml(title)}</span>` +
            `</div>` +
            `<div class="ag-parcel-tooltip-subtitle">${escapeHtml(subtitle)}</div>` +
            `</div>`
          : `<div class="ag-parcel-dot-badge w-2.5 h-2.5 rounded-full border border-white shadow-sm ${isSelected ? 'ag-parcel-dot-badge-selected' : ''}" style="background-color: ${cropColor};"></div>`;

        const icon = L.divIcon({
          className: 'ag-parcel-div-icon',
          html,
          iconSize: showLabel ? undefined : [10, 10],
          iconAnchor: showLabel ? undefined : [5, 5],
        });

        return (
          <Marker
            key={item.id}
            position={[item.lat, item.lng]}
            icon={icon}
            pane="parcelCentroidPane"
            interactive={true}
            eventHandlers={{
              add: (e) => {
                attachDomInteractions(e.target.getElement());
              },
              click: (e) => {
                if (!onParcelSelectRef.current) return;
                L.DomEvent.stopPropagation(e);
                if (item.feature) {
                  onParcelSelectRef.current(item.feature as GeoJSON.Feature<GeoJSON.Polygon>);
                }
              },
            }}
            ref={(marker) => {
              if (marker) {
                attachDomInteractions(marker.getElement());
              }
            }}
          />
        );
      })}
    </>
  );
});
