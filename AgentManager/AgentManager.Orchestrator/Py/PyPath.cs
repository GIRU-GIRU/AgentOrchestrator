namespace AgentManager.Orchestrator.Py;

/// <summary>Python 3.13's ntpath: join, splitroot, normpath, isabs, abspath, normcase, relpath.</summary>
public static class PyPath
{
    private const char SEP = '\\';

    public static string NormCase(string path)
    {
        return Native.Win32.InvariantLowercase(path.Replace('/', SEP));
    }

    public static (string Drive, string Root, string Tail) SplitRoot(string p)
    {
        var normp = p.Replace('/', SEP);
        if (normp.StartsWith(SEP))
        {
            if (normp.Length > 1 && normp[1] == SEP)
            {
                var start = normp.Length >= 8 && normp[..8].ToUpperInvariant() == "\\\\?\\UNC\\" ? 8 : 2;
                var index = normp.IndexOf(SEP, start);
                if (index == -1)
                {
                    return (p, "", "");
                }
                var index2 = normp.IndexOf(SEP, index + 1);
                if (index2 == -1)
                {
                    return (p, "", "");
                }
                return (p[..index2], p.Substring(index2, 1), p[(index2 + 1)..]);
            }
            return ("", p[..1], p[1..]);
        }
        if (normp.Length > 1 && normp[1] == ':')
        {
            if (normp.Length > 2 && normp[2] == SEP)
            {
                return (p[..2], p.Substring(2, 1), p[3..]);
            }
            return (p[..2], "", p[2..]);
        }
        return ("", "", p);
    }

    public static string Join(string path, params string[] paths)
    {
        var (resultDrive, resultRoot, resultPath) = SplitRoot(path);
        foreach (var p in paths)
        {
            var (pDrive, pRoot, pPath) = SplitRoot(p);
            if (pRoot.Length > 0)
            {
                if (pDrive.Length > 0 || resultDrive.Length == 0)
                {
                    resultDrive = pDrive;
                }
                resultRoot = pRoot;
                resultPath = pPath;
                continue;
            }
            if (pDrive.Length > 0 && pDrive != resultDrive)
            {
                if (!string.Equals(pDrive.ToLowerInvariant(), resultDrive.ToLowerInvariant(), StringComparison.Ordinal))
                {
                    resultDrive = pDrive;
                    resultRoot = pRoot;
                    resultPath = pPath;
                    continue;
                }
                resultDrive = pDrive;
            }
            if (resultPath.Length > 0 && resultPath[^1] != '\\' && resultPath[^1] != '/')
            {
                resultPath += SEP;
            }
            resultPath += pPath;
        }
        if (resultPath.Length > 0 && resultRoot.Length == 0 && resultDrive.Length > 0 && !":\\/".Contains(resultDrive[^1]))
        {
            return resultDrive + SEP + resultPath;
        }
        return resultDrive + resultRoot + resultPath;
    }

    public static string NormPath(string path)
    {
        path = path.Replace('/', SEP);
        var (drive, root, tail) = SplitRoot(path);
        var prefix = drive + root;
        var comps = tail.Split(SEP).ToList();
        var i = 0;
        while (i < comps.Count)
        {
            if (comps[i].Length == 0 || comps[i] == ".")
            {
                comps.RemoveAt(i);
            }
            else if (comps[i] == "..")
            {
                if (i > 0 && comps[i - 1] != "..")
                {
                    comps.RemoveRange(i - 1, 2);
                    i--;
                }
                else if (i == 0 && root.Length > 0)
                {
                    comps.RemoveAt(i);
                }
                else
                {
                    i++;
                }
            }
            else
            {
                i++;
            }
        }
        if (prefix.Length == 0 && comps.Count == 0)
        {
            comps.Add(".");
        }
        return prefix + string.Join(SEP, comps);
    }

    public static bool IsAbs(string path)
    {
        var s = (path.Length > 3 ? path[..3] : path).Replace('/', SEP);
        return (s.Length >= 3 && s[1] == ':' && s[2] == SEP) || s.StartsWith("\\\\", StringComparison.Ordinal);
    }

    public static string AbsPath(string path)
    {
        var normal = NormPath(path);
        try
        {
            return Path.GetFullPath(normal);
        }
        catch (Exception exception) when (exception is ArgumentException or IOException or NotSupportedException)
        {
            if (!IsAbs(normal))
            {
                normal = Join(Directory.GetCurrentDirectory(), normal);
            }
            return NormPath(normal);
        }
    }

    public static string RelPath(string path, string start)
    {
        if (path.Length == 0)
        {
            throw new PyException("ValueError", "no path specified");
        }
        var startAbs = AbsPath(NormPath(start));
        var pathAbs = AbsPath(NormPath(path));
        var (startDrive, _, startRest) = SplitRoot(startAbs);
        var (pathDrive, _, pathRest) = SplitRoot(pathAbs);
        if (NormCase(startDrive) != NormCase(pathDrive))
        {
            throw new PyException("ValueError", "path is on mount " + PyStr.Repr(pathDrive) + ", start on mount " + PyStr.Repr(startDrive));
        }
        var startList = startRest.Split(SEP).Where(x => x.Length > 0).ToList();
        var pathList = pathRest.Split(SEP).Where(x => x.Length > 0).ToList();
        var i = 0;
        while (i < startList.Count && i < pathList.Count && NormCase(startList[i]) == NormCase(pathList[i]))
        {
            i++;
        }
        var rel = Enumerable.Repeat("..", startList.Count - i).Concat(pathList.Skip(i)).ToList();
        return rel.Count == 0 ? "." : string.Join(SEP, rel);
    }

    /// <summary>os.path.dirname</summary>
    public static string DirName(string path)
    {
        var (drive, root, tail) = SplitRoot(path);
        var i = tail.Length;
        while (i > 0 && tail[i - 1] != '\\' && tail[i - 1] != '/')
        {
            i--;
        }
        var head = tail[..i].TrimEnd('\\', '/');
        return drive + root + head;
    }
}
