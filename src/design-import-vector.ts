// Version 3 Photoshop vector masks use 26-byte path records. Coordinates
// are signed 8.24 fractions of the document, in vertical/horizontal order.
type Point = [number,number];
type Knot = { before:Point; anchor:Point; after:Point };
type Path = { op:number; edges:[Point,Point][] };
type Budget = { vector:number; subdivisions:number };

function check(valid: unknown): asserts valid {
	if (!valid) throw new Error("Unsupported or damaged vector mask. Use closed bounded Bezier paths or psdEffects merged.");
}

function mid(a: Point, b: Point): Point {
	return [(a[0]+b[0])/2,(a[1]+b[1])/2];
}

// The two control points must lie close to the corresponding thirds of
// the chord. This also handles loops and collinear curves that turn back.
function flatten(edge: Path["edges"], a: Point, b: Point, c: Point, d: Point, budget:Budget, depth = 0) {
	check(--budget.subdivisions >= 0);
	const flat = (i:number) => Math.abs(3*b[i]-2*a[i]-d[i]) <= 0.375 && Math.abs(3*c[i]-2*d[i]-a[i]) <= 0.375;
	if ((a === b && c === d) || (flat(0) && flat(1))) {
		check(edge.length < 4096);
		if (a[1] !== d[1]) edge.push([a,d]);
		return;
	}
	check(depth < 12);
	const ab = mid(a,b), bc = mid(b,c), cd = mid(c,d);
	const l = mid(ab,bc), r = mid(bc,cd), p = mid(l,r);
	flatten(edge,a,ab,l,p,budget,depth+1);
	flatten(edge,p,r,cd,d,budget,depth+1);
}

function paths(data: Buffer, width: number, height: number, budget:Budget) {
	check(data.length >= 8 && data.length <= 8+26*1024+3 && data.readUInt32BE() === 3);
	const flags = data.readUInt32BE(4);
	const padding = (data.length-8)%26;
	check(!(flags & ~7) && padding <= 3 && data.subarray(data.length-padding).every(v=>v===0));
	let offset = 8, initial = false, initialSeen = false, fillSeen = false, subpaths = 0;
	const result: Path[] = [];
	const next = () => {
		check(offset+26 <= data.length);
		const record = data.subarray(offset,offset+26);
		offset += 26;
		return record;
	};
	const point = (r:Buffer,pos:number):Point => {
		const x = r.readInt32BE(pos+4)/16777216, y = r.readInt32BE(pos)/16777216;
		check(x >= -1 && x <= 2 && y >= -1 && y <= 2);
		return [x*width,y*height];
	};
	while (offset < data.length-padding) {
		const r = next(), selector = r.readUInt16BE();
		if (selector === 6) {
			check(!fillSeen && r.subarray(2).every(v=>!v));
			fillSeen = true;
			continue;
		}
		if (selector === 8) {
			check(!initialSeen && r.readUInt16BE(2) <= 1);
			initialSeen = true;
			initial = !!r.readUInt16BE(2);
			continue;
		}
		const count = r.readUInt16BE(2), op = r.readInt16BE(4);
		check(selector === 0 && count >= 2 && count <= 512 && op >= -1 && op <= 3 && ++subpaths <= 32);
		const knots: Knot[] = [];
		for (let i=0;i<count;i++) {
			const k = next();
			check(k.readUInt16BE() === 1 || k.readUInt16BE() === 2);
			knots.push({before:point(k,2),anchor:point(k,10),after:point(k,18)});
		}
		const merged = op === -1 && result.length > 0;
		const edges: Path["edges"] = merged ? result[result.length-1].edges : [];
		for (let i=0;i<count;i++) {
			const a = knots[i], b = knots[(i+1)%count];
			if (a.anchor.every((v,k)=>v === a.after[k]) && b.anchor.every((v,k)=>v === b.before[k]))
				flatten(edges,a.anchor,a.anchor,b.anchor,b.anchor,budget);
			else flatten(edges,a.anchor,a.after,b.before,b.anchor,budget);
		}
		if (!merged) result.push({op:op === -1 ? 1 : op,edges});
	}
	check(result.length || initialSeen || (flags & 4));
	// A leading subtraction or intersection acts on the entire canvas.
	// The separate initial fill describes a mask with no path components.
	if (result.length) initial = result[0].op === 2 || result[0].op === 3;
	return {flags,initial,result};
}

export function vectorMask(data:Buffer, canvas:{width:number;height:number}, box:{x:number;y:number;width:number;height:number},
	rgba:Buffer, budget:Budget, saved:"shape"|"mask"|undefined) {
	const {flags,initial,result} = paths(data,canvas.width,canvas.height,budget);
	// A vector shape's saved transparency can include its own fill and stroke.
	// Multiplying it by the same generated mask a second time squares the alpha.
	if (flags & 4 || saved) return;
	const {width,height} = box;
	const samples = 4, stride = width*samples;
	const row = new Uint8Array(stride);
	// Include sorting the worst-case number of intersections per scanline.
	const work = result.reduce((sum,p)=>sum+stride+p.edges.length*(1+Math.ceil(Math.log2(p.edges.length+1))), stride)*height*samples;
	budget.vector -= work;
	check(budget.vector >= 0);
	const coverage = new Uint8Array(width);
	for (let y=0;y<height;y++) {
		coverage.fill(0);
		for (let sub=0;sub<samples;sub++) {
			const py = box.y+y+(sub+0.5)/samples;
			row.fill(+initial);
			for (const {op,edges} of result) {
				const hits:number[] = [];
				for (const [a,b] of edges) {
					if ((a[1]>py) === (b[1]>py)) continue;
					hits.push(a[0]+(b[0]-a[0])*(py-a[1])/(b[1]-a[1]));
				}
				hits.sort((a,b)=>a-b);
				check(!(hits.length%2));
				let j=0;
				for (let x=0;x<stride;x++) {
					const px = box.x+(x+0.5)/samples;
					while (j<hits.length && hits[j]<=px) j++;
					const inside = j&1;
					row[x] = op === 0 ? row[x]^inside : op === 1 ? row[x]|inside :
						op === 2 ? row[x]&(1-inside) : row[x]&inside;
				}
			}
			for (let i=0;i<stride;i++) coverage[Math.floor(i/samples)] += row[i] ^ (flags&1);
		}
		for (let x=0;x<width;x++) {
			const pos = 4*(y*width+x)+3;
			rgba[pos] = Math.round(rgba[pos]*coverage[x]/(samples*samples));
		}
	}
}
