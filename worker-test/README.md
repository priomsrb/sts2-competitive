# Test Worker

A small test of the plan to host ranked play on Cloudflare: one Durable Object per run, seeds over a WebSocket. It holds no
real runs. It's here to measure what Cloudflare's docs don't say:

1. **Do sleeping connections work on the free plan?** Do objects sleep, and is the time between seeds free?
2. **How long does a seed take when the object was asleep?**
3. **How long do seeds take from where people play?** India and the rest of Asia haven't been checked.

Seeds here use a random secret per run, and results hold only the visitor's country, the data centres and the times.

## On this PC

    npm install
    npx wrangler types      # after every change to wrangler.jsonc
    npm run check
    npm run dev             # http://localhost:8790

Wrangler needs a newer Node than many PCs have, so `npm install` puts one in this folder. Use `npm run` or `npm exec` to get it.

## On Cloudflare

    npx wrangler login
    npm run deploy          # prints the address

Then, with that address:

| Question | How |
| --- | --- |
| 1 | `npm run measure -- ADDRESS --hour` plays a whole run at a player's pace. Next, open the Worker's Durable Objects metrics on the dashboard. About 2 GB-s means the gaps are free; about 450 means they aren't. Requests should show about 45, or about 850 if messages aren't counted 20 to 1. Do it on a day with no other tests |
| 2 | `npm run measure -- ADDRESS`: "after sleep" against "seed" |
| 3 | Send the address to people elsewhere: the page runs the test and lists everyone's results. `npm run measure -- ADDRESS apac,apac-ne,weur` puts the object in other regions, but still measures from this PC |

An object leaves memory after 10 quiet seconds. A run asks for a seed every 4.5 seconds on average, so most seeds should find it
awake.

To take it down, with its results: `npx wrangler delete`.
