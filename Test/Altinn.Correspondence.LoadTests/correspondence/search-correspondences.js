/**
 * List-only load test for GET /correspondence.
 *
 * get-correspondence.js also loads details, Dialogporten and content, so its
 * duration is not the search query. This script calls only the list endpoint,
 * with the same shape as the slow production call: a date window, one resource,
 * and role RecipientAndSender. The caller is the service owner enterprise token.
 * onBehalfOf stays the end user, which is the party the query filters on.
 *
 * Each branch of that query is limited, so a closed-loop run (fixed VUs) sends
 * more requests after the query gets faster. Compare latency and throughput
 * together, and keep replica count, VUs, duration and this window the same
 * between the before and after runs.
 *
 * SEARCH_ROLE           Recipient | Sender | RecipientAndSender (default RecipientAndSender)
 * SEARCH_WINDOW_DAYS    days back from now (default 30). 0 omits the date filter.
 * SEARCH_FROM, SEARCH_TO  ISO timestamps. When both are set they replace the window.
 */
import http from 'k6/http';
import exec from 'k6/execution';
import { Trend, Rate } from 'k6/metrics';
import { URL, describe, expect, uuidv4, getEnterpriseToken } from '../common/testimports.js';
import { serviceOwners } from '../common/readTestdata.js';
import { baseUrlCorrespondence, buildOptions } from '../common/config.js';
export { setup as setup } from '../common/readTestdata.js';

const searchLabel = 'search correspondences';
const labels = [searchLabel];

export const options = buildOptions(labels);

const idsReturned = new Trend('search_ids');
const emptyResults = new Rate('search_empty');

const traceCalls = (__ENV.traceCalls ?? 'false') === 'true';
const searchRole = __ENV.SEARCH_ROLE || 'RecipientAndSender';
const windowDays = (__ENV.SEARCH_WINDOW_DAYS == null || __ENV.SEARCH_WINDOW_DAYS === '') ? 30 : Number(__ENV.SEARCH_WINDOW_DAYS);
const searchFrom = __ENV.SEARCH_FROM;
const searchTo = __ENV.SEARCH_TO;

if (!['Recipient', 'Sender', 'RecipientAndSender'].includes(searchRole)) {
    throw new Error(`Invalid SEARCH_ROLE: ${searchRole}`);
}
if (Number.isNaN(windowDays) || windowDays < 0) {
    throw new Error(`Invalid SEARCH_WINDOW_DAYS: ${__ENV.SEARCH_WINDOW_DAYS}`);
}

const dateWindow = resolveDateWindow();
console.log(`search correspondences role=${searchRole} from=${dateWindow?.from ?? '(none)'} to=${dateWindow?.to ?? '(none)'}`);

export default function (data) {
    const myEndUsers = data[exec.vu.idInTest - 1];
    const ix = exec.vu.iterationInInstance % myEndUsers.length;
    searchCorrespondences(serviceOwners[0], myEndUsers[ix], traceCalls);
}

function searchCorrespondences(serviceOwner, endUser, traceCalls) {
    const traceparent = uuidv4();
    const tokenOptions = {
        scopes: serviceOwner.scopes,
        orgno: serviceOwner.orgno,
        consumerOrgNo: serviceOwner.orgno,
        org: serviceOwner.org
    };
    const paramsWithToken = {
        headers: {
            Authorization: 'Bearer ' + getEnterpriseToken(tokenOptions),
            traceparent: traceparent,
            'Content-Type': 'application/json',
            'Accept': '*/*, application/json',
            'Accept-Encoding': 'gzip, deflate, br',
            'Connection': 'keep-alive'
        },
        tags: { name: searchLabel, search_role: searchRole }
    };

    if (traceCalls) {
        paramsWithToken.tags.traceparent = traceparent;
        paramsWithToken.tags.enduser = endUser.ssn;
    }

    describe('search correspondences', () => {
        const url = new URL(baseUrlCorrespondence);
        url.searchParams.append('resourceId', serviceOwner.resource);
        url.searchParams.append('role', searchRole);
        url.searchParams.append('onBehalfOf', endUser.ssn);
        if (dateWindow) {
            url.searchParams.append('from', dateWindow.from);
            url.searchParams.append('to', dateWindow.to);
        }

        const response = http.get(url.toString(), paramsWithToken);
        expect(response.status, 'response status').to.equal(200);
        if (response.status !== 200) {
            return;
        }

        const body = response.json();
        const count = body && Array.isArray(body.ids) ? body.ids.length : 0;
        idsReturned.add(count);
        emptyResults.add(count === 0);
    });
}

function resolveDateWindow() {
    if (searchFrom && searchTo) {
        return { from: searchFrom, to: searchTo };
    }
    if (windowDays === 0) {
        return null;
    }
    const to = new Date();
    const from = new Date(to.getTime() - windowDays * 24 * 60 * 60 * 1000);
    return { from: from.toISOString(), to: to.toISOString() };
}
