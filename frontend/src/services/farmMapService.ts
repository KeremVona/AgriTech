import { sampleFarmMap } from '../data/sampleFarmMap.ts';
import type { GisDataMode, ParcelMapData } from '../types/farmMap.ts';
import type { ParcelFormData } from '../types/parcelMetadata.ts';
import { parseParcelCollection } from '../utils/farmMapGeometry.ts';
import { buildParcelCreatePayload, findCrop, findSoil } from '../utils/parcelMetadataPolicy.ts';

export const PARCELS_WRITE_PATH = '/api/v1/parcels';

class AvailabilityError extends Error {}

function callerAbort(): DOMException {
  return new DOMException('Parcel request cancelled.', 'AbortError');
}

function sampleData(fallbackReason: string | null): ParcelMapData {
  // Normalize and clone through the same contract as live data on every load.
  return { collection: parseParcelCollection(sampleFarmMap), source: 'sample', fallbackReason };
}

function generateParcelId(): string {
  if (typeof crypto !== 'undefined' && typeof crypto.randomUUID === 'function') {
    return crypto.randomUUID();
  }
  return `parcel-${Date.now()}-${Math.random().toString(36).slice(2, 9)}`;
}

function buildOptimisticFeature<G extends GeoJSON.Polygon | GeoJSON.MultiPolygon = GeoJSON.Polygon | GeoJSON.MultiPolygon>(
  id: string,
  parcel: ParcelFormData,
  geometry: G,
  areaHa: number,
  fieldId?: string | null
): GeoJSON.Feature<G> {
  const matchedCrop = findCrop(
    parcel.cropName,
    (parcel as any)?.crop_name,
    parcel.crop,
    parcel.cropId,
    (parcel as any)?.crop_id,
  );
  const matchedSoil = findSoil(
    parcel.soilProfileName,
    (parcel as any)?.soil_profile_name,
    parcel.soil,
    parcel.soilProfileId,
    (parcel as any)?.soil_profile_id,
  );

  const cropName = matchedCrop?.name || parcel.cropName || (parcel as any)?.crop_name || parcel.crop || null;
  const cropId = matchedCrop?.id || parcel.cropId || (parcel as any)?.crop_id || null;
  const soilProfileName = matchedSoil?.name || parcel.soilProfileName || (parcel as any)?.soil_profile_name || parcel.soil || null;
  const soilProfileId = matchedSoil?.id || parcel.soilProfileId || (parcel as any)?.soil_profile_id || null;
  const resolvedFieldId = parcel.fieldId ?? (parcel as any)?.field_id ?? fieldId ?? null;
  const plantingDate = parcel.plantingDate || (parcel as any)?.planting_date || null;
  const name = parcel.name || 'Unnamed parcel';

  return {
    type: 'Feature',
    id,
    geometry,
    properties: {
      id,
      name,
      field_id: resolvedFieldId,
      field_name: null,
      crop_id: cropId,
      crop_name: cropName,
      soil_profile_id: soilProfileId,
      soil_profile_name: soilProfileName,
      area_hectares: areaHa,
      planting_date: plantingDate,
    },
  };
}

/**
 * Sends one parcel request with a 5 s limit and caller cancellation. A 404, 5xx, network failure or
 * timeout throws AvailabilityError; any other HTTP error is a plain Error.
 */
async function requestParcels<T>(options: {
  url: string;
  init: RequestInit;
  signal?: AbortSignal;
  fetchImpl: typeof fetch;
  timeoutMessage: string;
  failureLabel: string;
  read: (response: Response) => Promise<T>;
}): Promise<T> {
  const { url, init, signal, fetchImpl, timeoutMessage, failureLabel, read } = options;
  const controller = new AbortController();
  const abortFromCaller = () => controller.abort(callerAbort());
  let rejectOnAbort: () => void = () => {};
  const cancelled = new Promise<never>((_, reject) => {
    rejectOnAbort = () => reject(controller.signal.reason);
    controller.signal.addEventListener('abort', rejectOnAbort, { once: true });
  });
  signal?.addEventListener('abort', abortFromCaller, { once: true });
  const timeout = setTimeout(() => {
    controller.abort(new AvailabilityError(timeoutMessage));
  }, 5000);

  try {
    const request = async (): Promise<T> => {
      let response: Response;
      try {
        response = await fetchImpl(url, { ...init, signal: controller.signal });
      } catch (error) {
        if (controller.signal.aborted) throw controller.signal.reason;
        throw new AvailabilityError('Live parcel API is unreachable (network failure).', { cause: error });
      }
      if (!response.ok) {
        const message = `${failureLabel} (HTTP ${response.status}).`;
        if (response.status === 404 || (response.status >= 500 && response.status < 600)) throw new AvailabilityError(message);
        throw new Error(message);
      }
      return read(response);
    };
    // A race also bounds fetch/body implementations that ignore AbortSignal.
    return await Promise.race([request(), cancelled]);
  } catch (error) {
    if (signal?.aborted) throw callerAbort();
    throw error;
  } finally {
    clearTimeout(timeout);
    signal?.removeEventListener('abort', abortFromCaller);
    controller.signal.removeEventListener('abort', rejectOnAbort);
  }
}

function parcelWriteUrl(apiBaseUrl: string, parcelId?: string): string {
  const url = `${apiBaseUrl.replace(/\/$/, '')}${PARCELS_WRITE_PATH}`;
  return parcelId === undefined ? url : `${url}/${encodeURIComponent(parcelId)}`;
}

function jsonWriteInit(method: 'POST' | 'PUT', payload: unknown): RequestInit {
  return {
    method,
    headers: {
      'Content-Type': 'application/json',
      Accept: 'application/geo+json, application/json',
    },
    body: JSON.stringify(payload),
  };
}

/** Write responses may have no JSON body (e.g. an empty 201 or 204). */
async function readOptionalJson(response: Response): Promise<any> {
  try {
    return await response.json();
  } catch {
    return null;
  }
}

export async function loadParcelMapData(options: {
  apiBaseUrl: string;
  parcelsPath: string;
  mode: GisDataMode;
  signal?: AbortSignal;
  fetchImpl?: typeof fetch;
}): Promise<ParcelMapData> {
  const { apiBaseUrl, parcelsPath, mode, signal, fetchImpl = fetch } = options;
  if (signal?.aborted) throw callerAbort();
  if (mode === 'sample') return sampleData(null);

  try {
    return await requestParcels({
      url: `${apiBaseUrl.replace(/\/$/, '')}/${parcelsPath.replace(/^\//, '')}`,
      init: { headers: { Accept: 'application/geo+json, application/json' } },
      signal,
      fetchImpl,
      timeoutMessage: 'Live parcel request timed out after 5,000 ms.',
      failureLabel: 'Live parcel request failed',
      // JSON and contract failures are hard errors, even if they throw TypeError.
      read: async (response): Promise<ParcelMapData> => ({
        collection: parseParcelCollection(await response.json()),
        source: 'api',
        fallbackReason: null,
      }),
    });
  } catch (error) {
    if (mode === 'auto' && error instanceof AvailabilityError) return sampleData(error.message);
    throw error;
  }
}

export async function saveParcel(options: {
  apiBaseUrl: string;
  mode: GisDataMode;
  parcel: ParcelFormData;
  geometry: GeoJSON.Polygon;
  areaHa: number;
  fieldId?: string | null;
  signal?: AbortSignal;
  fetchImpl?: typeof fetch;
}): Promise<GeoJSON.Feature<GeoJSON.Polygon>> {
  const {
    apiBaseUrl,
    mode,
    parcel,
    geometry,
    areaHa,
    fieldId,
    signal,
    fetchImpl = fetch,
  } = options;

  if (signal?.aborted) throw callerAbort();
  const effectiveParcel = { ...parcel, fieldId: parcel.fieldId ?? fieldId ?? null };
  if (mode === 'sample') {
    return buildOptimisticFeature(generateParcelId(), effectiveParcel, geometry, areaHa, effectiveParcel.fieldId);
  }

  return requestParcels({
    url: parcelWriteUrl(apiBaseUrl),
    init: jsonWriteInit('POST', buildParcelCreatePayload(effectiveParcel, geometry)),
    signal,
    fetchImpl,
    timeoutMessage: 'Live parcel save request timed out after 5,000 ms.',
    failureLabel: 'Live parcel request failed',
    read: async (response) => {
      const json = await readOptionalJson(response);
      if (json && json.type === 'Feature') return json;
      const respId = String(json?.id ?? generateParcelId());
      return buildOptimisticFeature(respId, { ...effectiveParcel, ...(json?.properties ?? json) }, geometry, areaHa, effectiveParcel.fieldId);
    },
  });
}

export async function updateParcelMetadata(options: {
  apiBaseUrl: string;
  mode: GisDataMode;
  parcelId: string;
  data: ParcelFormData;
  geometry?: GeoJSON.Polygon | GeoJSON.MultiPolygon;
  areaHa?: number;
  signal?: AbortSignal;
  fetchImpl?: typeof fetch;
}): Promise<GeoJSON.Feature<GeoJSON.Polygon | GeoJSON.MultiPolygon>> {
  const {
    apiBaseUrl,
    mode,
    parcelId,
    data,
    geometry,
    areaHa,
    signal,
    fetchImpl = fetch,
  } = options;

  if (signal?.aborted) throw callerAbort();
  const effectiveGeom: GeoJSON.Polygon | GeoJSON.MultiPolygon = geometry ?? { type: 'Polygon', coordinates: [] };
  const effectiveArea = areaHa ?? (data as any).area_hectares ?? 0;

  if (mode === 'sample') {
    return buildOptimisticFeature(parcelId, data, effectiveGeom, effectiveArea, data.fieldId);
  }

  return requestParcels({
    url: parcelWriteUrl(apiBaseUrl, parcelId),
    init: jsonWriteInit('PUT', buildParcelCreatePayload(data, geometry)),
    signal,
    fetchImpl,
    timeoutMessage: 'Live parcel update request timed out after 5,000 ms.',
    failureLabel: 'Live parcel update failed',
    read: async (response) => {
      const json = await readOptionalJson(response);
      if (json && json.type === 'Feature') return json;
      return buildOptimisticFeature(parcelId, { ...data, ...(json?.properties ?? json) }, effectiveGeom, effectiveArea, data.fieldId);
    },
  });
}

export async function deleteParcelBoundary(options: {
  apiBaseUrl: string;
  mode: GisDataMode;
  parcelId: string;
  signal?: AbortSignal;
  fetchImpl?: typeof fetch;
}): Promise<{ success: boolean; id: string }> {
  const {
    apiBaseUrl,
    mode,
    parcelId,
    signal,
    fetchImpl = fetch,
  } = options;

  if (signal?.aborted) throw callerAbort();
  if (mode === 'sample') {
    return { success: true, id: parcelId };
  }

  return requestParcels({
    url: parcelWriteUrl(apiBaseUrl, parcelId),
    init: { method: 'DELETE', headers: { Accept: 'application/json' } },
    signal,
    fetchImpl,
    timeoutMessage: 'Live parcel delete request timed out after 5,000 ms.',
    failureLabel: 'Live parcel delete failed',
    read: async () => ({ success: true, id: parcelId }),
  });
}
