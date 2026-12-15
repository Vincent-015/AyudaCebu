'use strict';

const REQUEST_STATUSES = Object.freeze([
  Object.freeze({ id: 1, name: 'Under Verification' }),
  Object.freeze({ id: 2, name: 'Approved' }),
  Object.freeze({ id: 3, name: 'Pledged' }),
  Object.freeze({ id: 4, name: 'Fulfilled' }),
  Object.freeze({ id: 5, name: 'Rejected' }),
]);

const DONATION_STATUSES = Object.freeze([
  Object.freeze({ id: 1, name: 'Pending Approval' }),
  Object.freeze({ id: 2, name: 'Approved' }),
  Object.freeze({ id: 3, name: 'Rejected' }),
  Object.freeze({ id: 4, name: 'Reserved' }),
  Object.freeze({ id: 5, name: 'Completed' }),
  Object.freeze({ id: 6, name: 'Cancelled' }),
  Object.freeze({ id: 7, name: 'Expired' }),
]);

const statusIds = statuses => Object.freeze(Object.fromEntries(statuses.map(({ id, name }) => [name, id])));

module.exports = {
  REQUEST_STATUSES,
  DONATION_STATUSES,
  REQUEST_STATUS_ID: statusIds(REQUEST_STATUSES),
  DONATION_STATUS_ID: statusIds(DONATION_STATUSES),
};
