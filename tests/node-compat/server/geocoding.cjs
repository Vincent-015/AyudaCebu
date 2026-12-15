'use strict';
// Test adapter. HTTP-level geocoding tests run against the C# server through app.cjs.
// The module-level geocoder tests (createGeocoder) are ported to xUnit: tests/Ayuda.Tests/GeocoderTests.cs.
function validCoordinates(latitude, longitude) {
  return Number.isFinite(latitude) && latitude >= -90 && latitude <= 90
    && Number.isFinite(longitude) && longitude >= -180 && longitude <= 180;
}
function createGeocoder() {
  throw new Error('The geocoder module is C# now; these checks live in tests/Ayuda.Tests/GeocoderTests.cs.');
}
class GeocodingError extends Error {}
module.exports = { createGeocoder, GeocodingError, validCoordinates };
