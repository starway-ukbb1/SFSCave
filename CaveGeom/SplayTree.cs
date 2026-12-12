// Splay tree — port of splaytree v3.1.2 (MIT) core operations used by polygon-clipping.
// Generic keyed tree with comparator; supports add/insert/find/prev/next/remove/pop.
using System;

namespace CaveGeom
{
    public class SplayNode<TKey, TValue>
    {
        public TKey key;
        public TValue data;
        public SplayNode<TKey, TValue> left;
        public SplayNode<TKey, TValue> right;
        public SplayNode(TKey k, TValue d) { key = k; data = d; left = null; right = null; }
    }

    public class SplayTree<TKey, TValue>
    {
        public delegate int Comparator(TKey a, TKey b);
        SplayNode<TKey, TValue> _root;
        int _size;
        readonly Comparator _comparator;

        public SplayTree(Comparator comparator) { _comparator = comparator; _root = null; _size = 0; }
        public int size { get { return _size; } }
        public SplayNode<TKey, TValue> root { get { return _root; } }

        static SplayNode<TKey, TValue> Splay(TKey i, SplayNode<TKey, TValue> t, Comparator cmp)
        {
            var N = new SplayNode<TKey, TValue>(default(TKey), default(TValue));
            var l = N; var r = N;
            while (true)
            {
                int c = cmp(i, t.key);
                if (c < 0)
                {
                    if (t.left == null) break;
                    if (cmp(i, t.left.key) < 0)
                    {
                        var y = t.left; t.left = y.right; y.right = t; t = y;
                        if (t.left == null) break;
                    }
                    r.left = t; r = t; t = t.left;
                }
                else if (c > 0)
                {
                    if (t.right == null) break;
                    if (cmp(i, t.right.key) > 0)
                    {
                        var y = t.right; t.right = y.left; y.left = t; t = y;
                        if (t.right == null) break;
                    }
                    l.right = t; l = t; t = t.right;
                }
                else break;
            }
            l.right = t.left;
            r.left = t.right;
            t.left = N.right;
            t.right = N.left;
            return t;
        }

        // Add if absent (returns splayed node, existing if duplicate)
        public SplayNode<TKey, TValue> Add(TKey key, TValue data)
        {
            var node = new SplayNode<TKey, TValue>(key, data);
            if (_root == null) { node.left = node.right = null; _size++; _root = node; return _root; }
            var t = Splay(key, _root, _comparator);
            int c = _comparator(key, t.key);
            if (c == 0) { _root = t; return _root; }
            if (c < 0) { node.left = t.left; node.right = t; t.left = null; }
            else { node.right = t.right; node.left = t; t.right = null; }
            _size++;
            _root = node;
            return _root;
        }

        // Insert allowing duplicates
        public SplayNode<TKey, TValue> Insert(TKey key, TValue data)
        {
            _size++;
            if (_root == null) { _root = new SplayNode<TKey, TValue>(key, data); return _root; }
            var t = Splay(key, _root, _comparator);
            var node = new SplayNode<TKey, TValue>(key, data);
            int c = _comparator(key, t.key);
            if (c < 0) { node.left = t.left; node.right = t; t.left = null; }
            else { node.right = t.right; node.left = t; t.right = null; }
            _root = node;
            return _root;
        }

        public void Remove(TKey key) { _root = RemoveInternal(key, _root); }

        SplayNode<TKey, TValue> RemoveInternal(TKey i, SplayNode<TKey, TValue> t)
        {
            if (t == null) return null;
            t = Splay(i, t, _comparator);
            int c = _comparator(i, t.key);
            if (c == 0)
            {
                SplayNode<TKey, TValue> x;
                if (t.left == null) x = t.right;
                else
                {
                    x = Splay(i, t.left, _comparator);
                    x.right = t.right;
                }
                _size--;
                return x;
            }
            return t;
        }

        public struct PopResult { public TKey key; public TValue data; }

        public PopResult Pop()
        {
            var node = _root;
            if (node != null)
            {
                while (node.left != null) node = node.left;
                _root = Splay(node.key, _root, _comparator);
                _root = RemoveInternal(node.key, _root);
                return new PopResult { key = node.key, data = node.data };
            }
            return default(PopResult);
        }

        // Find without splaying
        public SplayNode<TKey, TValue> FindStatic(TKey key)
        {
            var cur = _root;
            while (cur != null)
            {
                int c = _comparator(key, cur.key);
                if (c == 0) return cur;
                cur = c < 0 ? cur.left : cur.right;
            }
            return null;
        }

        // Find with splaying (key becomes root)
        public SplayNode<TKey, TValue> Find(TKey key)
        {
            if (_root != null)
            {
                _root = Splay(key, _root, _comparator);
                if (_comparator(key, _root.key) != 0) return null;
            }
            return _root;
        }

        public SplayNode<TKey, TValue> Next(SplayNode<TKey, TValue> d)
        {
            var root = _root; SplayNode<TKey, TValue> successor = null;
            if (d.right != null) { successor = d.right; while (successor.left != null) successor = successor.left; return successor; }
            while (root != null)
            {
                int c = _comparator(d.key, root.key);
                if (c == 0) break;
                if (c < 0) { successor = root; root = root.left; }
                else root = root.right;
            }
            return successor;
        }

        public SplayNode<TKey, TValue> Prev(SplayNode<TKey, TValue> d)
        {
            var root = _root; SplayNode<TKey, TValue> pred = null;
            if (d.left != null) { pred = d.left; while (pred.right != null) pred = pred.right; return pred; }
            while (root != null)
            {
                int c = _comparator(d.key, root.key);
                if (c == 0) break;
                if (c < 0) root = root.left;
                else { pred = root; root = root.right; }
            }
            return pred;
        }
    }
}
