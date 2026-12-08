const baseUrl = pm.variables.replaceIn('{{baseUrl}}');
const totalRequests = 20;
let completed = 0;
let successCount = 0;
let conflictCount = 0;
let otherCount = 0;

pm.test('Pre-test reset returned 200', function () {
    pm.response.to.have.status(200);
});

for (let i = 0; i < totalRequests; i++) {
    pm.sendRequest({
        url: `${baseUrl}/Inventory/buy`,
        method: 'POST'
    }, function (err, res) {
        completed++;

        if (err) {
            otherCount++;
            console.error(`Request #${i + 1} error:`, err);
        } else if (res.code === 200) {
            successCount++;
        } else if (res.code === 409) {
            conflictCount++;
        } else {
            otherCount++;
            console.warn(`Request #${i + 1} unexpected status:`, res.code, res.text());
        }

        if (completed === totalRequests) {
            pm.sendRequest({
                url: `${baseUrl}/Inventory/stock`,
                method: 'GET'
            }, function (stockErr, stockRes) {
                const stockJson = !stockErr && stockRes ? stockRes.json() : {};
                const finalStock = stockJson.remainingStock;

                console.log('=== Concurrent Purchase Test Report ===');
                console.log('Successful purchases (HTTP 200):', successCount);
                console.log('Rejected purchases (HTTP 409):', conflictCount);
                console.log('Other responses / errors:', otherCount);
                console.log('Final remaining stock:', finalStock);

                pm.collectionVariables.set('lastSuccessCount', successCount);
                pm.collectionVariables.set('lastConflictCount', conflictCount);
                pm.collectionVariables.set('lastFinalStock', finalStock);

                pm.test(`Summary -> Succeeded (200): ${successCount}, Rejected (409): ${conflictCount}, Final Stock: ${finalStock}`, function () {
                    pm.expect(completed).to.eql(totalRequests);
                });

                pm.test('Exactly 5 purchases succeeded (HTTP 200)', function () {
                    pm.expect(successCount).to.eql(5);
                });

                pm.test('Remaining 15 purchases rejected (HTTP 409 Conflict)', function () {
                    pm.expect(conflictCount).to.eql(15);
                });

                pm.test('Final stock is 0 and never negative', function () {
                    pm.expect(finalStock).to.eql(0);
                    pm.expect(finalStock).to.be.at.least(0);
                });
            });
        }
    });
}