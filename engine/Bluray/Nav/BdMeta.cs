// SPDX-License-Identifier: LGPL-2.1-or-later
// BDMV/META/DL/bdmt_<lang>.xml, the disc library metadata: the disc's name and its place in a set.
// Port of the disc title part of libbluray src/libbluray/bdnav/meta_parse.c (which uses libxml2) and
// of meta_get's language choice: "eng" first (DEFAULT_LANGUAGE), else the first file found.
// Copyright (C) 2010 fraxinas, (C) 2012-2017 Petri Hintukainen, LGPL-2.1-or-later.

using System;
using System.Collections.Generic;
using System.IO;
using System.Xml;

namespace xISOBurn.Bluray.Nav
{
    internal sealed class BdMeta
    {
        public const string DefaultLanguage = "eng";

        public string Language = "";
        /// <summary>di:title/di:name, e.g. "Glee - Season 1 Disc 1"; "" if missing.</summary>
        public string Name = "";
        public int NumSets, SetNumber;

        /// <summary>
        /// meta_get: the bdmt_xxx.xml file names of BDMV/META/DL (as listed); returns the one to read,
        /// or null.
        /// </summary>
        public static string Choose(IList<string> fileNames)
        {
            string first = null;
            foreach (var f in fileNames)
            {
                if (f.Length != 12 || !f.StartsWith("bdmt_", StringComparison.OrdinalIgnoreCase) ||
                    !f.EndsWith(".xml", StringComparison.OrdinalIgnoreCase)) continue;
                if (f.Substring(5, 3).ToLowerInvariant() == DefaultLanguage) return f;
                if (first == null) first = f;
            }
            return first;
        }

        /// <summary>Parses a bdmt file; null with the reason if it cannot be read.</summary>
        public static BdMeta Parse(byte[] xml, string language, out string error)
        {
            error = null;
            var meta = new BdMeta { Language = (language ?? "").ToLowerInvariant() };
            var settings = new XmlReaderSettings
            {
                DtdProcessing = DtdProcessing.Ignore,
                XmlResolver = null,
                IgnoreComments = true,
                IgnoreWhitespace = true,
            };
            try
            {
                var path = new List<string>();
                using (var reader = XmlReader.Create(new MemoryStream(xml), settings))
                {
                    // ReadElementContentAsString leaves the reader on the next node already: do not Read() again then.
                    bool positioned = false;
                    while (positioned || reader.Read())
                    {
                        positioned = false;
                        if (reader.NodeType == XmlNodeType.Element)
                        {
                            bool empty = reader.IsEmptyElement;
                            string name = reader.LocalName;
                            string parent = path.Count > 0 ? path[path.Count - 1] : "";
                            if (parent == "title" && !empty && (name == "name" || name == "numSets" || name == "setNumber"))
                            {
                                // _parseManifestNode: children of <title> (inside discinfo)
                                string value = reader.ReadElementContentAsString().Trim();
                                if (name == "name") meta.Name = value;
                                else if (name == "numSets") meta.NumSets = ToInt(value);
                                else meta.SetNumber = ToInt(value);
                                positioned = true;
                                continue;
                            }
                            if (!empty) path.Add(name);
                        }
                        else if (reader.NodeType == XmlNodeType.EndElement && path.Count > 0)
                        {
                            path.RemoveAt(path.Count - 1);
                        }
                    }
                }
                return meta;
            }
            catch (XmlException ex)
            {
                error = ex.Message;
                return null;
            }
        }

        private static int ToInt(string s)
        {
            int v;
            return int.TryParse((s ?? "").Trim(), out v) ? v : 0;
        }

        public string Describe()
        {
            return "\"" + Name + "\"" + (NumSets > 1 ? " (disc " + SetNumber + " of " + NumSets + ")" : "");
        }
    }
}
